// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using System.Net;
using System.Text;
using Headless.Checks;
using Headless.HtmlRendering.Internal;

namespace Headless.HtmlRendering;

/// <summary>
/// Derives clean, readable <c>text/plain</c> content from rendered email HTML without third-party dependencies.
/// </summary>
/// <remarks>
/// Strips <c>&lt;style&gt;</c>, <c>&lt;script&gt;</c>, <c>&lt;head&gt;</c>, <c>&lt;title&gt;</c>, <c>&lt;svg&gt;</c>,
/// HTML and Outlook MSO comments, elements marked <c>data-skip-in-text="true"</c>, and hidden preheader blocks
/// (<c>display:none</c> or <c>mso-hide:all</c>). Preserves headings, paragraphs, blockquotes, ordered and unordered
/// lists, preformatted blocks, RTL/LTR Unicode text, and readable <c>Label (url)</c> links.
/// </remarks>
[PublicAPI]
public static class HtmlPlainText
{
    private readonly record struct BlockPrefix(string First, string Rest);

    private readonly record struct BlockSpec(int Open, int Close, BlockPrefix? Prefix = null);

    private sealed class HtmlNode
    {
        public string? TagName { get; init; }

        public string? Text { get; init; }

        public IReadOnlyList<HtmlAttribute> Attributes { get; init; } = [];

        public List<HtmlNode>? Children { get; set; }

        public bool IsText => TagName is null;

        public string? GetAttribute(string name)
        {
            foreach (var attribute in Attributes)
            {
                if (string.Equals(attribute.Name, name, StringComparison.Ordinal))
                {
                    return attribute.DecodedValue;
                }
            }

            return null;
        }
    }

    private sealed class OpenBlock(BlockSpec spec)
    {
        public BlockSpec Spec { get; } = spec;

        public List<string> Segments { get; } = [];

        public int Leading { get; set; } = spec.Open;

        public int Stash { get; set; }

        public bool PendingSpace { get; set; }
    }

    private sealed class OrderedListState(int next, int prefixLength, bool nested)
    {
        public int Next { get; set; } = next;

        public int PrefixLength { get; } = prefixLength;

        public bool Nested { get; } = nested;
    }

    private sealed class WalkFrame(
        HtmlNode? parent,
        IReadOnlyList<HtmlNode> children,
        bool inPre,
        bool openedBlock,
        int textStartSegmentIndex,
        OrderedListState? orderedList
    )
    {
        public HtmlNode? Parent { get; } = parent;

        public IReadOnlyList<HtmlNode> Children { get; } = children;

        public int Index { get; set; }

        public bool InPre { get; } = inPre;

        public bool OpenedBlock { get; } = openedBlock;

        public int TextStartSegmentIndex { get; } = textStartSegmentIndex;

        public OrderedListState? OrderedList { get; } = orderedList;
    }

    private static readonly FrozenSet<string> _SkippedTags = FrozenSet.ToFrozenSet(
        ["head", "noscript", "script", "style", "svg", "template", "title"],
        StringComparer.Ordinal
    );

    private static readonly FrozenDictionary<string, BlockSpec> _TagBlocks = new Dictionary<string, BlockSpec>(
        StringComparer.Ordinal
    )
    {
        ["article"] = new(2, 2),
        ["aside"] = new(2, 2),
        ["blockquote"] = new(2, 2, new BlockPrefix("> ", "> ")),
        ["dd"] = new(1, 1),
        ["div"] = new(2, 2),
        ["dl"] = new(2, 2),
        ["dt"] = new(1, 1),
        ["footer"] = new(2, 2),
        ["form"] = new(2, 2),
        ["h1"] = new(2, 2),
        ["h2"] = new(2, 2),
        ["h3"] = new(2, 2),
        ["h4"] = new(2, 2),
        ["h5"] = new(2, 2),
        ["h6"] = new(2, 2),
        ["header"] = new(2, 2),
        ["hr"] = new(2, 2),
        ["main"] = new(2, 2),
        ["nav"] = new(2, 2),
        ["p"] = new(2, 2),
        ["pre"] = new(2, 2),
        ["section"] = new(2, 2),
        ["table"] = new(2, 2),
        ["td"] = new(1, 1),
        ["th"] = new(1, 1),
        ["tr"] = new(1, 1),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Converts rendered HTML markup into clean plain text.</summary>
    /// <param name="html">The rendered HTML document or fragment.</param>
    /// <param name="options">Optional conversion settings; defaults to <see cref="HtmlPlainTextOptions.Default"/>.</param>
    /// <returns>The derived plain-text string with LF (<c>\n</c>) line endings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="html"/> is <see langword="null"/>.</exception>
    [Pure]
    public static string Convert(string html, HtmlPlainTextOptions? options = null)
    {
        Argument.IsNotNull(html);

        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var resolvedOptions = options ?? HtmlPlainTextOptions.Default;
        var rootChildren = _BuildTree(HtmlTokenizer.Tokenize(html));
        var body = _FindBody(rootChildren);
        var startNodes = body?.Children ?? rootChildren;

        var blocks = new List<OpenBlock> { new(new BlockSpec(0, 0)) };
        var stack = new List<WalkFrame>
        {
            new(body, startNodes, inPre: false, openedBlock: false, textStartSegmentIndex: 0, orderedList: null),
        };

        while (stack.Count > 0)
        {
            var frame = stack[^1];
            if (frame.Index >= frame.Children.Count)
            {
                stack.RemoveAt(stack.Count - 1);
                _ExitElement(frame, blocks, resolvedOptions);
                continue;
            }

            var node = frame.Children[frame.Index];
            frame.Index++;
            _EnterNode(node, frame, stack, blocks, resolvedOptions);
        }

        return string.Concat(blocks[0].Segments).Trim('\n');
    }

    private static List<HtmlNode> _BuildTree(List<HtmlToken> tokens)
    {
        var root = new HtmlNode { TagName = "#root", Children = [] };
        var openElements = new List<HtmlNode> { root };

        foreach (var token in tokens)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Text:
                    if (token.Value.Length > 0)
                    {
                        var parent = openElements[^1];
                        parent.Children ??= [];
                        parent.Children.Add(new HtmlNode { Text = token.Value });
                    }
                    break;

                case HtmlTokenKind.StartTag:
                    _AutoCloseImplicitParent(openElements, token.Value);
                    var element = new HtmlNode { TagName = token.Value, Attributes = token.Attributes };
                    var currentParent = openElements[^1];
                    currentParent.Children ??= [];
                    currentParent.Children.Add(element);

                    if (!token.IsSelfClosing)
                    {
                        openElements.Add(element);
                    }
                    break;

                case HtmlTokenKind.EndTag:
                    for (var i = openElements.Count - 1; i >= 1; i--)
                    {
                        if (string.Equals(openElements[i].TagName, token.Value, StringComparison.Ordinal))
                        {
                            openElements.RemoveRange(i, openElements.Count - i);
                            break;
                        }
                    }
                    break;

                case HtmlTokenKind.Comment:
                case HtmlTokenKind.Doctype:
                    break;
            }
        }

        return root.Children!;
    }

    private static void _AutoCloseImplicitParent(List<HtmlNode> openElements, string incomingTag)
    {
        if (openElements.Count <= 1)
        {
            return;
        }

        var currentTag = openElements[^1].TagName;
        if (
            (incomingTag is "li" && currentTag is "li")
            || (currentTag is "p" && (incomingTag is "p" or "ul" or "ol" || _TagBlocks.ContainsKey(incomingTag)))
            || (incomingTag is "dt" or "dd" && currentTag is "dt" or "dd")
            || (incomingTag is "td" or "th" && currentTag is "td" or "th")
            || (incomingTag is "tr" && currentTag is "tr" or "td" or "th")
        )
        {
            openElements.RemoveAt(openElements.Count - 1);
            if (incomingTag is "tr" && openElements.Count > 1 && openElements[^1].TagName is "tr")
            {
                openElements.RemoveAt(openElements.Count - 1);
            }
        }
    }

    private static HtmlNode? _FindBody(IReadOnlyList<HtmlNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.TagName is "body")
            {
                return node;
            }

            if (node.TagName is "html" && node.Children is not null)
            {
                foreach (var child in node.Children)
                {
                    if (child.TagName is "body")
                    {
                        return child;
                    }
                }
            }
        }

        return null;
    }

    private static void _EnterNode(
        HtmlNode node,
        WalkFrame frame,
        List<WalkFrame> stack,
        List<OpenBlock> blocks,
        HtmlPlainTextOptions options
    )
    {
        if (node.IsText)
        {
            var decoded = WebUtility.HtmlDecode(node.Text!);
            if (frame.InPre)
            {
                var normalized = decoded.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
                if (normalized.Length > 0)
                {
                    _WriteWord(blocks[^1], normalized);
                }
            }
            else
            {
                _WriteCollapsedText(blocks[^1], decoded);
            }

            return;
        }

        var tagName = node.TagName!;

        if (_SkippedTags.Contains(tagName) || _ShouldSkipElement(node))
        {
            return;
        }

        if (tagName is "img")
        {
            if (options.IncludeImageAltText)
            {
                var alt = node.GetAttribute("alt");
                if (!string.IsNullOrWhiteSpace(alt))
                {
                    _WriteCollapsedText(blocks[^1], alt);
                }
            }

            return;
        }

        var parentTag = frame.Parent?.TagName;
        BlockSpec? blockSpec = _TagBlocks.TryGetValue(tagName, out var foundSpec) ? foundSpec : null;
        OrderedListState? orderedList = null;

        if (tagName is "ul")
        {
            var breaks = parentTag is "li" ? 1 : 2;
            blockSpec = new BlockSpec(breaks, breaks);
        }
        else if (tagName is "li" && parentTag is "ul")
        {
            // Enclosing <li> blocks already indent continuation lines with their own Rest prefix.
            blockSpec = new BlockSpec(1, 1, new BlockPrefix("- ", "  "));
        }
        else if (tagName is "ol")
        {
            var nested = parentTag is "li";
            var startAttr = node.GetAttribute("start");
            var start = int.TryParse(startAttr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 1;

            var itemCount = 0;
            if (node.Children is not null)
            {
                foreach (var child in node.Children)
                {
                    if (child.TagName is "li")
                    {
                        itemCount++;
                    }
                }
            }

            var prefixLength = 0;
            for (var n = start; n < start + itemCount; n++)
            {
                var prefix = $"{n.ToString(CultureInfo.InvariantCulture)}. ";
                if (prefix.Length > prefixLength)
                {
                    prefixLength = prefix.Length;
                }
            }

            var breaks = nested ? 1 : 2;
            blockSpec = new BlockSpec(breaks, breaks);
            orderedList = new OrderedListState(start, prefixLength, nested);
        }
        else if (tagName is "li" && parentTag is "ol" && frame.OrderedList is not null)
        {
            var list = frame.OrderedList;
            var prefix = $"{list.Next.ToString(CultureInfo.InvariantCulture)}. ".PadRight(list.PrefixLength);
            list.Next++;
            blockSpec = new BlockSpec(1, 1, new BlockPrefix(prefix, new string(' ', list.PrefixLength)));
        }
        else if (tagName is "li")
        {
            blockSpec = new BlockSpec(1, 1, new BlockPrefix("- ", "  "));
        }

        if (blockSpec is { } openedSpec)
        {
            blocks.Add(new OpenBlock(openedSpec));
        }

        if (tagName is "hr")
        {
            if (!string.IsNullOrEmpty(options.DividerText))
            {
                _WriteWord(blocks[^1], options.DividerText);
            }
        }
        else if (tagName is "br")
        {
            var top = blocks[^1];
            top.PendingSpace = false;
            top.Segments.Add("\n");
        }

        stack.Add(
            new WalkFrame(
                node,
                node.Children ?? [],
                frame.InPre || tagName is "pre",
                blockSpec.HasValue,
                blocks[^1].Segments.Count,
                orderedList
            )
        );
    }

    private static void _ExitElement(WalkFrame frame, List<OpenBlock> blocks, HtmlPlainTextOptions options)
    {
        var element = frame.Parent;
        if (element is null)
        {
            return;
        }

        if (element.TagName is "a" && options.PreserveLinks)
        {
            var rawHref = element.GetAttribute("href")?.Trim() ?? string.Empty;
            if (rawHref.Length > 0 && !rawHref.StartsWith('#', StringComparison.Ordinal))
            {
                var displayHref = _NormalizeDisplayHref(rawHref);
                var top = blocks[^1];
                var anchorText = _JoinSegmentsFrom(top.Segments, frame.TextStartSegmentIndex).Trim();

                if (anchorText.Length == 0)
                {
                    _WriteWord(top, displayHref);
                }
                else if (
                    !string.Equals(anchorText, displayHref, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(anchorText, rawHref, StringComparison.OrdinalIgnoreCase)
                )
                {
                    top.PendingSpace = true;
                    _WriteWord(top, $"({displayHref})");
                }
            }
        }

        if (frame.OpenedBlock)
        {
            _CloseBlock(blocks);
        }
    }

    private static void _CloseBlock(List<OpenBlock> blocks)
    {
        var child = blocks[^1];
        blocks.RemoveAt(blocks.Count - 1);
        var parent = blocks[^1];

        var content = string.Concat(child.Segments);

        if (child.Spec.Prefix is { } prefix)
        {
            var trimmed = content.Trim('\n');
            content =
                trimmed.Length > 0
                    ? prefix.First + trimmed.Replace("\n", $"\n{prefix.Rest}", StringComparison.Ordinal)
                    : string.Empty;
        }

        if (content.Length == 0)
        {
            parent.Stash = Math.Max(parent.Stash, child.Stash);
            return;
        }

        var breaks = Math.Max(parent.Stash, child.Leading);
        if (parent.Segments.Count > 0)
        {
            if (breaks > 0)
            {
                parent.Segments.Add(new string('\n', breaks));
            }

            parent.Segments.Add(content);
        }
        else
        {
            parent.Segments.Add(content);
            parent.Leading = Math.Max(parent.Leading, breaks);
        }

        parent.Stash = Math.Max(child.Stash, child.Spec.Close);
    }

    private static void _WriteWord(OpenBlock block, string value)
    {
        if (block.Stash > 0)
        {
            block.Segments.Add(new string('\n', block.Stash));
        }
        else if (
            block.PendingSpace
            && block.Segments.Count > 0
            && !block.Segments[^1].EndsWith('\n', StringComparison.Ordinal)
        )
        {
            block.Segments.Add(" ");
        }

        block.Stash = 0;
        block.PendingSpace = false;
        block.Segments.Add(value);
    }

    private static void _WriteCollapsedText(OpenBlock block, string text)
    {
        var i = 0;
        var length = text.Length;

        while (i < length)
        {
            if (_IsCollapsibleWhitespace(text[i]))
            {
                while (i < length && _IsCollapsibleWhitespace(text[i]))
                {
                    i++;
                }

                block.PendingSpace = true;
            }
            else
            {
                var wordStart = i;
                while (i < length && !_IsCollapsibleWhitespace(text[i]))
                {
                    i++;
                }

                _WriteWord(block, text[wordStart..i]);
            }
        }
    }

    private static bool _IsCollapsibleWhitespace(char ch) =>
        ch is ' ' or '\t' or '\n' or '\r' or '\f' or '\u00A0' or '\u200B';

    private static bool _ShouldSkipElement(HtmlNode node)
    {
        var skipAttr = node.GetAttribute("data-skip-in-text");
        if (string.Equals(skipAttr?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var style = node.GetAttribute("style");
        if (string.IsNullOrWhiteSpace(style))
        {
            return false;
        }

        return _HasHiddenInlineStyle(style);
    }

    private static bool _HasHiddenInlineStyle(string style)
    {
        foreach (var rawDeclaration in style.Split(';'))
        {
            var colon = rawDeclaration.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            var property = rawDeclaration[..colon].Trim();
            var value = rawDeclaration[(colon + 1)..].Trim();

            if (
                (
                    string.Equals(property, "display", StringComparison.OrdinalIgnoreCase)
                    && _ValueStartsWithKeyword(value, "none")
                )
                || (
                    string.Equals(property, "mso-hide", StringComparison.OrdinalIgnoreCase)
                    && _ValueStartsWithKeyword(value, "all")
                )
            )
            {
                return true;
            }
        }

        return false;
    }

    private static bool _ValueStartsWithKeyword(string value, string keyword)
    {
        if (!value.StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (value.Length == keyword.Length)
        {
            return true;
        }

        var next = value[keyword.Length];
        return char.IsWhiteSpace(next) || next == '!';
    }

    private static string _NormalizeDisplayHref(string href)
    {
        if (href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            return href["mailto:".Length..];
        }

        if (href.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
        {
            return href["tel:".Length..];
        }

        return href;
    }

    private static string _JoinSegmentsFrom(List<string> segments, int startIndex)
    {
        if (startIndex >= segments.Count)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (var i = startIndex; i < segments.Count; i++)
        {
            sb.Append(segments[i]);
        }

        return sb.ToString();
    }
}
