// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;

namespace Headless.HtmlRendering.Internal;

internal static class CssScanner
{
    internal readonly record struct Declaration(string Property, string Value, int Line);

    /// <summary>
    /// Removes <c>/* ... */</c> comments outside quoted CSS strings while preserving line breaks so
    /// reported line numbers stay accurate and replacing each comment with whitespace so adjacent tokens do not merge.
    /// </summary>
    public static string StripComments(string css)
    {
        if (!css.Contains("/*", StringComparison.Ordinal))
        {
            return css;
        }

        var sb = new StringBuilder(css.Length);
        var inQuote = '\0';
        var i = 0;

        while (i < css.Length)
        {
            var ch = css[i];

            if (inQuote != '\0')
            {
                sb.Append(ch);
                if (ch == '\\' && i + 1 < css.Length)
                {
                    sb.Append(css[i + 1]);
                    i += 2;
                    continue;
                }

                if (ch == inQuote)
                {
                    inQuote = '\0';
                }

                i++;
                continue;
            }

            if (ch == '\\' && i + 1 < css.Length)
            {
                sb.Append(ch);
                sb.Append(css[i + 1]);
                i += 2;
                continue;
            }

            if (ch is '\'' or '"')
            {
                inQuote = ch;
                sb.Append(ch);
                i++;
                continue;
            }

            if (ch == '/' && i + 1 < css.Length && css[i + 1] == '*')
            {
                var end = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    break;
                }

                sb.Append(' ');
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

            sb.Append(ch);
            i++;
        }

        return sb.ToString();
    }

    /// <summary>
    /// Parses a CSS declaration list (such as an inline <c>style</c> attribute) into individual declarations,
    /// ignoring semicolons inside quoted strings or <c>(...)</c> function arguments such as <c>url(data:...;...)</c>.
    /// </summary>
    public static List<Declaration> ParseDeclarations(string declarations, int line = 1)
    {
        var stripped = StripComments(declarations);
        var result = new List<Declaration>();
        var inQuote = '\0';
        var parenDepth = 0;
        var segmentStart = 0;
        var segmentLine = line;
        var currentLine = line;

        for (var i = 0; i < stripped.Length; i++)
        {
            var ch = stripped[i];

            if (ch == '\n')
            {
                currentLine++;
            }

            if (inQuote != '\0')
            {
                if (ch == '\\' && i + 1 < stripped.Length)
                {
                    if (stripped[i + 1] == '\n')
                    {
                        currentLine++;
                    }

                    i++;
                    continue;
                }

                if (ch == inQuote)
                {
                    inQuote = '\0';
                }

                continue;
            }

            if (ch == '\\' && i + 1 < stripped.Length)
            {
                if (stripped[i + 1] == '\n')
                {
                    currentLine++;
                }

                i++;
                continue;
            }

            if (ch is '\'' or '"')
            {
                inQuote = ch;
                continue;
            }

            if (ch == '(')
            {
                parenDepth++;
                continue;
            }

            if (ch == ')' && parenDepth > 0)
            {
                parenDepth--;
                continue;
            }

            if (ch == ';' && parenDepth == 0)
            {
                _TryAddDeclaration(stripped.AsSpan(segmentStart, i - segmentStart), segmentLine, result);
                segmentStart = i + 1;
                segmentLine = currentLine;
            }
        }

        if (segmentStart < stripped.Length)
        {
            _TryAddDeclaration(stripped.AsSpan(segmentStart), segmentLine, result);
        }

        return result;
    }

    /// <summary>
    /// Extracts all CSS declarations from a stylesheet block, supporting nested rules (<c>@media</c>, CSS nesting),
    /// quoted strings containing braces or semicolons, and semicolons inside <c>(...)</c> such as <c>data:</c> URIs.
    /// </summary>
    public static List<Declaration> ParseStylesheetDeclarations(string css, int baseLine = 1)
    {
        var stripped = StripComments(css);
        var result = new List<Declaration>();
        var inQuote = '\0';
        var parenDepth = 0;
        var braceDepth = 0;
        var segmentStart = 0;
        var segmentLine = baseLine;
        var currentLine = baseLine;

        for (var i = 0; i < stripped.Length; i++)
        {
            var ch = stripped[i];

            if (ch == '\n')
            {
                currentLine++;
            }

            if (inQuote != '\0')
            {
                if (ch == '\\' && i + 1 < stripped.Length)
                {
                    if (stripped[i + 1] == '\n')
                    {
                        currentLine++;
                    }

                    i++;
                    continue;
                }

                if (ch == inQuote)
                {
                    inQuote = '\0';
                }

                continue;
            }

            if (ch == '\\' && i + 1 < stripped.Length)
            {
                if (stripped[i + 1] == '\n')
                {
                    currentLine++;
                }

                i++;
                continue;
            }

            if (ch is '\'' or '"')
            {
                inQuote = ch;
                continue;
            }

            if (ch == '(')
            {
                parenDepth++;
                continue;
            }

            if (ch == ')' && parenDepth > 0)
            {
                parenDepth--;
                continue;
            }

            if (parenDepth > 0)
            {
                continue;
            }

            if (ch == '{')
            {
                // Everything between the previous delimiter and '{' is a selector or at-rule prelude, not a declaration.
                braceDepth++;
                segmentStart = i + 1;
                segmentLine = currentLine;
            }
            else if (ch == '}')
            {
                if (braceDepth > 0)
                {
                    _TryAddDeclaration(stripped.AsSpan(segmentStart, i - segmentStart), segmentLine, result);
                    braceDepth--;
                }

                segmentStart = i + 1;
                segmentLine = currentLine;
            }
            else if (ch == ';')
            {
                if (braceDepth > 0)
                {
                    _TryAddDeclaration(stripped.AsSpan(segmentStart, i - segmentStart), segmentLine, result);
                }

                segmentStart = i + 1;
                segmentLine = currentLine;
            }
        }

        return result;
    }

    private static void _TryAddDeclaration(ReadOnlySpan<char> raw, int line, List<Declaration> result)
    {
        var colon = _FindColonOutsideQuotesAndParens(raw);
        if (colon <= 0)
        {
            return;
        }

        // Advance reported line across leading whitespace/newlines (and preserved comment newlines) to the declaration itself.
        var lineOffset = 0;
        for (var i = 0; i < colon && char.IsWhiteSpace(raw[i]); i++)
        {
            if (raw[i] == '\n')
            {
                lineOffset++;
            }
        }

        var property = raw[..colon].Trim();
        var value = raw[(colon + 1)..].Trim();
        if (property.Length == 0 || value.Length == 0)
        {
            return;
        }

        result.Add(new Declaration(property.ToString(), value.ToString(), line + lineOffset));
    }

    private static int _FindColonOutsideQuotesAndParens(ReadOnlySpan<char> span)
    {
        var inQuote = '\0';
        var parenDepth = 0;

        for (var i = 0; i < span.Length; i++)
        {
            var ch = span[i];
            if (inQuote != '\0')
            {
                if (ch == '\\' && i + 1 < span.Length)
                {
                    i++;
                    continue;
                }

                if (ch == inQuote)
                {
                    inQuote = '\0';
                }

                continue;
            }

            if (ch == '\\' && i + 1 < span.Length)
            {
                i++;
                continue;
            }

            if (ch is '\'' or '"')
            {
                inQuote = ch;
                continue;
            }

            if (ch == '(')
            {
                parenDepth++;
                continue;
            }

            if (ch == ')' && parenDepth > 0)
            {
                parenDepth--;
                continue;
            }

            if (ch == ':' && parenDepth == 0)
            {
                return i;
            }
        }

        return -1;
    }
}
