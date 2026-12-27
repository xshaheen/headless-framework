// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using System.Net;
using System.Text;

namespace Headless.HtmlRendering.Internal;

/// <summary>
/// Lightweight, single-pass HTML tokenizer shared by <see cref="HtmlPlainText"/> and email compatibility validation.
/// Handles raw-text elements (<c>style</c>, <c>script</c>, <c>title</c>, <c>textarea</c>, <c>noscript</c>), void
/// elements, HTML and Outlook MSO comments, and 1-based line tracking without external parser dependencies.
/// </summary>
internal static class HtmlTokenizer
{
    private static readonly FrozenSet<string> _RawTextTags = FrozenSet.ToFrozenSet(
        ["script", "style", "title", "textarea", "noscript"],
        StringComparer.Ordinal
    );

    internal static readonly FrozenSet<string> VoidTags = FrozenSet.ToFrozenSet(
        ["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"],
        StringComparer.Ordinal
    );

    public static List<HtmlToken> Tokenize(string html)
    {
        var tokens = new List<HtmlToken>();
        var foreignStack = new List<string>();
        var length = html.Length;
        var index = 0;
        var line = 1;

        while (index < length)
        {
            var ltIndex = html.IndexOf('<', index, StringComparison.Ordinal);

            if (ltIndex < 0)
            {
                var remaining = html[index..];
                tokens.Add(HtmlToken.Text(remaining, line));
                break;
            }

            if (ltIndex > index)
            {
                var text = html[index..ltIndex];
                tokens.Add(HtmlToken.Text(text, line));
                line += _CountNewlines(text);
                index = ltIndex;
            }

            var tokenLine = line;

            // HTML or MSO conditional comment: <!-- ... -->
            // HTML5 also terminates abrupt-closing empty comments (<!--> and <!--->) and --!> comment closers.
            if (_StartsWithOrdinal(html, index, "<!--"))
            {
                var (commentEnd, closerLength) = FindCommentEnd(html, index + 2, index + 4);
                if (commentEnd < 0)
                {
                    var content = html[(index + 4)..];
                    tokens.Add(HtmlToken.Comment(content, tokenLine));
                    break;
                }

                var rawComment = html[index..(commentEnd + closerLength)];
                var commentBody = commentEnd <= index + 4 ? string.Empty : html[(index + 4)..commentEnd];
                tokens.Add(HtmlToken.Comment(commentBody, tokenLine));
                line += _CountNewlines(rawComment);
                index = commentEnd + closerLength;
                continue;
            }

            // Doctype or other markup declaration: <!DOCTYPE ...> / <![CDATA[...]]>
            if (index + 1 < length && html[index + 1] == '!')
            {
                if (_StartsWithOrdinal(html, index, "<![CDATA["))
                {
                    var cdataEnd = html.IndexOf("]]>", index + 9, StringComparison.Ordinal);
                    if (cdataEnd < 0)
                    {
                        var cdataBody = html[(index + 9)..];
                        tokens.Add(HtmlToken.Text(cdataBody, tokenLine));
                        break;
                    }

                    var rawCdata = html[index..(cdataEnd + 3)];
                    tokens.Add(HtmlToken.Text(html[(index + 9)..cdataEnd], tokenLine));
                    line += _CountNewlines(rawCdata);
                    index = cdataEnd + 3;
                    continue;
                }

                var declEnd = html.IndexOf('>', index + 2, StringComparison.Ordinal);
                if (declEnd < 0)
                {
                    tokens.Add(HtmlToken.Doctype(html[index..], tokenLine));
                    break;
                }

                var decl = html[index..(declEnd + 1)];
                tokens.Add(HtmlToken.Doctype(decl, tokenLine));
                line += _CountNewlines(decl);
                index = declEnd + 1;
                continue;
            }

            // Processing instruction: <? ... ?>
            if (index + 1 < length && html[index + 1] == '?')
            {
                var piEnd = html.IndexOf('>', index + 2, StringComparison.Ordinal);
                if (piEnd < 0)
                {
                    break;
                }

                var pi = html[index..(piEnd + 1)];
                line += _CountNewlines(pi);
                index = piEnd + 1;
                continue;
            }

            // End tag: </tagName ...>
            if (index + 1 < length && html[index + 1] == '/')
            {
                var nameStart = index + 2;
                if (nameStart < length && _IsTagNameStart(html[nameStart]))
                {
                    var nameEnd = nameStart;
                    while (nameEnd < length && _IsTagNameChar(html[nameEnd]))
                    {
                        nameEnd++;
                    }

                    var tagName = html[nameStart..nameEnd].ToLowerInvariant();
                    if (foreignStack.Count > 0)
                    {
                        for (var i = foreignStack.Count - 1; i >= 0; i--)
                        {
                            if (string.Equals(foreignStack[i], tagName, StringComparison.Ordinal))
                            {
                                foreignStack.RemoveRange(i, foreignStack.Count - i);
                                break;
                            }
                        }
                    }

                    var gtIndex = html.IndexOf('>', nameEnd, StringComparison.Ordinal);
                    if (gtIndex < 0)
                    {
                        tokens.Add(HtmlToken.EndTag(tagName, tokenLine));
                        break;
                    }

                    var rawEndTag = html[index..(gtIndex + 1)];
                    tokens.Add(HtmlToken.EndTag(tagName, tokenLine));
                    line += _CountNewlines(rawEndTag);
                    index = gtIndex + 1;
                    continue;
                }
            }

            // Start tag: <tagName attrs...>
            if (index + 1 < length && _IsTagNameStart(html[index + 1]))
            {
                var nameStart = index + 1;
                var nameEnd = nameStart;
                while (nameEnd < length && _IsTagNameChar(html[nameEnd]))
                {
                    nameEnd++;
                }

                var tagName = html[nameStart..nameEnd].ToLowerInvariant();
                var cursor = nameEnd;
                var attributes = new List<HtmlAttribute>();
                var selfClosing = false;

                while (cursor < length)
                {
                    cursor = _SkipWhitespace(html, cursor, ref line);

                    if (cursor >= length)
                    {
                        break;
                    }

                    if (html[cursor] == '>')
                    {
                        cursor++;
                        break;
                    }

                    if (html[cursor] == '/')
                    {
                        cursor++;
                        if (cursor < length && html[cursor] == '>')
                        {
                            selfClosing = true;
                            cursor++;
                            break;
                        }

                        continue;
                    }

                    // Parse attribute name
                    var attrStart = cursor;
                    while (
                        cursor < length && !char.IsWhiteSpace(html[cursor]) && html[cursor] is not ('=' or '>' or '/')
                    )
                    {
                        cursor++;
                    }

                    if (cursor == attrStart)
                    {
                        cursor++;
                        continue;
                    }

                    var attrName = html[attrStart..cursor].ToLowerInvariant();
                    cursor = _SkipWhitespace(html, cursor, ref line);

                    if (cursor < length && html[cursor] == '=')
                    {
                        cursor++;
                        cursor = _SkipWhitespace(html, cursor, ref line);

                        string attrValue;
                        if (cursor < length && html[cursor] is '"' or '\'')
                        {
                            var quote = html[cursor];
                            cursor++;
                            var valueStart = cursor;
                            while (cursor < length && html[cursor] != quote)
                            {
                                cursor++;
                            }

                            attrValue = html[valueStart..cursor];
                            line += _CountNewlines(attrValue);
                            if (cursor < length)
                            {
                                cursor++;
                            }
                        }
                        else
                        {
                            var valueStart = cursor;
                            while (cursor < length && !char.IsWhiteSpace(html[cursor]) && html[cursor] is not '>')
                            {
                                cursor++;
                            }

                            attrValue = html[valueStart..cursor];
                        }

                        attributes.Add(new HtmlAttribute(attrName, attrValue, HasValue: true));
                    }
                    else
                    {
                        attributes.Add(new HtmlAttribute(attrName, RawValue: null, HasValue: false));
                    }
                }

                var isForeignRoot = tagName is "svg" or "math";
                var inForeignContent = foreignStack.Count > 0;
                // HTML5 ignores trailing '/>' on standard non-void elements; only void tags and foreign elements self-close.
                var isVoid = VoidTags.Contains(tagName) || ((isForeignRoot || inForeignContent) && selfClosing);
                tokens.Add(new HtmlToken(HtmlTokenKind.StartTag, tagName, isVoid, attributes, tokenLine));
                index = cursor;

                if (isForeignRoot && !isVoid)
                {
                    foreignStack.Add(tagName);
                }

                // Raw-text elements consume everything until their matching </tagName>
                if (!isVoid && _RawTextTags.Contains(tagName))
                {
                    var rawStart = index;
                    var rawLine = line;
                    var closeIndex = _FindRawTextCloseTag(html, index, tagName);

                    if (closeIndex < 0)
                    {
                        if (rawStart < length)
                        {
                            tokens.Add(HtmlToken.Text(html[rawStart..], rawLine));
                        }

                        break;
                    }

                    if (closeIndex > rawStart)
                    {
                        var rawContent = html[rawStart..closeIndex];
                        tokens.Add(HtmlToken.Text(rawContent, rawLine));
                        line += _CountNewlines(rawContent);
                    }

                    index = closeIndex;
                }

                continue;
            }

            // Stray '<' that does not start a valid tag: treat as literal text
            tokens.Add(HtmlToken.Text("<", tokenLine));
            index++;
        }

        return tokens;
    }

    private static int _FindRawTextCloseTag(string html, int startIndex, string tagName)
    {
        var search = startIndex;
        var length = html.Length;
        var tagLength = tagName.Length;

        while (search < length)
        {
            var lt = html.IndexOf("</", search, StringComparison.Ordinal);
            if (lt < 0)
            {
                return -1;
            }

            var nameStart = lt + 2;
            var nameEnd = nameStart + tagLength;
            if (
                nameEnd <= length
                && html.AsSpan(nameStart, tagLength).Equals(tagName.AsSpan(), StringComparison.OrdinalIgnoreCase)
                && (nameEnd == length || html[nameEnd] is '>' or '/' || char.IsWhiteSpace(html[nameEnd]))
            )
            {
                return lt;
            }

            search = lt + 2;
        }

        return -1;
    }

    private static int _SkipWhitespace(string html, int index, ref int line)
    {
        while (index < html.Length && char.IsWhiteSpace(html[index]))
        {
            if (html[index] == '\r')
            {
                line++;
                if (index + 1 < html.Length && html[index + 1] == '\n')
                {
                    index++;
                }
            }
            else if (html[index] == '\n')
            {
                line++;
            }

            index++;
        }

        return index;
    }

    private static int _CountNewlines(string text)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                count++;
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }
            }
            else if (text[i] == '\n')
            {
                count++;
            }
        }

        return count;
    }

    private static bool _StartsWithOrdinal(string text, int index, string prefix)
    {
        return index + prefix.Length <= text.Length
            && text.AsSpan(index, prefix.Length).Equals(prefix.AsSpan(), StringComparison.Ordinal);
    }

    internal static (int Index, int Length) FindCommentEnd(string html, int normalStart, int bangStart)
    {
        var normalEnd = html.IndexOf("-->", normalStart, StringComparison.Ordinal);
        var bangEnd = bangStart <= html.Length ? html.IndexOf("--!>", bangStart, StringComparison.Ordinal) : -1;

        if (normalEnd >= 0 && (bangEnd < 0 || normalEnd <= bangEnd))
        {
            return (normalEnd, 3);
        }

        if (bangEnd >= 0)
        {
            return (bangEnd, 4);
        }

        return (-1, 0);
    }

    private static bool _IsTagNameStart(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z');

    private static bool _IsTagNameChar(char c) => _IsTagNameStart(c) || c is (>= '0' and <= '9') or '-' or ':' or '_';

    internal static string DecodeHtmlAttributeValue(string raw)
    {
        if (!raw.Contains('&', StringComparison.Ordinal))
        {
            return raw;
        }

        var sb = new StringBuilder(raw.Length);
        var i = 0;

        while (i < raw.Length)
        {
            if (raw[i] != '&')
            {
                var relativeAmp = raw.AsSpan(i).IndexOf('&');
                if (relativeAmp < 0)
                {
                    sb.Append(raw, i, raw.Length - i);
                    break;
                }

                sb.Append(raw, i, relativeAmp);
                i += relativeAmp;
            }

            // HTML5 named entities relevant to URL/control-char parsing that WebUtility.HtmlDecode (HTML 4) omits.
            if (_StartsWithOrdinal(raw, i, "&colon;"))
            {
                sb.Append(':');
                i += 7;
                continue;
            }

            if (_StartsWithOrdinal(raw, i, "&Tab;"))
            {
                sb.Append('\t');
                i += 5;
                continue;
            }

            if (_StartsWithOrdinal(raw, i, "&NewLine;"))
            {
                sb.Append('\n');
                i += 9;
                continue;
            }

            // Numeric character references, including HTML5 semicolon-less forms (e.g. &#106avascript:).
            if (i + 2 < raw.Length && raw[i + 1] == '#')
            {
                var isHex = raw[i + 2] is 'x' or 'X';
                var digitsStart = isHex ? i + 3 : i + 2;
                var cursor = digitsStart;

                if (isHex)
                {
                    while (cursor < raw.Length && Uri.IsHexDigit(raw[cursor]))
                    {
                        cursor++;
                    }
                }
                else
                {
                    while (cursor < raw.Length && raw[cursor] is >= '0' and <= '9')
                    {
                        cursor++;
                    }
                }

                if (cursor > digitsStart)
                {
                    var digits = raw.AsSpan(digitsStart, cursor - digitsStart);
                    var style = isHex ? NumberStyles.AllowHexSpecifier : NumberStyles.None;
                    var codePoint = int.TryParse(digits, style, CultureInfo.InvariantCulture, out var parsed)
                        ? parsed
                        : -1;

                    if (codePoint is >= 0 and <= 0xFFFF and not (>= 0xD800 and <= 0xDFFF))
                    {
                        sb.Append((char)codePoint);
                    }
                    else if (codePoint is > 0xFFFF and <= 0x10FFFF)
                    {
                        sb.Append(char.ConvertFromUtf32(codePoint));
                    }
                    else
                    {
                        sb.Append('\uFFFD');
                    }

                    if (cursor < raw.Length && raw[cursor] == ';')
                    {
                        cursor++;
                    }

                    i = cursor;
                    continue;
                }
            }

            // Single-pass decode of standard HTML4 named entities without double-decoding &amp;colon;.
            var semi = i + 1;
            while (semi < raw.Length && char.IsAsciiLetterOrDigit(raw[semi]) && semi - i <= 32)
            {
                semi++;
            }

            if (semi > i + 1 && semi < raw.Length && raw[semi] == ';')
            {
                sb.Append(WebUtility.HtmlDecode(raw[i..(semi + 1)]));
                i = semi + 1;
                continue;
            }

            sb.Append('&');
            i++;
        }

        return sb.ToString();
    }
}

internal enum HtmlTokenKind
{
    Text = 0,
    StartTag = 1,
    EndTag = 2,
    Comment = 3,
    Doctype = 4,
}

internal readonly record struct HtmlAttribute(string Name, string? RawValue, bool HasValue)
{
    public string DecodedValue =>
        HasValue && RawValue is not null ? HtmlTokenizer.DecodeHtmlAttributeValue(RawValue) : string.Empty;
}

internal readonly record struct HtmlToken(
    HtmlTokenKind Kind,
    string Value,
    bool IsSelfClosing,
    IReadOnlyList<HtmlAttribute> Attributes,
    int Line
)
{
    public static HtmlToken Text(string value, int line) =>
        new(HtmlTokenKind.Text, value, IsSelfClosing: false, [], line);

    public static HtmlToken EndTag(string name, int line) =>
        new(HtmlTokenKind.EndTag, name, IsSelfClosing: false, [], line);

    public static HtmlToken Comment(string body, int line) =>
        new(HtmlTokenKind.Comment, body, IsSelfClosing: false, [], line);

    public static HtmlToken Doctype(string value, int line) =>
        new(HtmlTokenKind.Doctype, value, IsSelfClosing: false, [], line);
}
