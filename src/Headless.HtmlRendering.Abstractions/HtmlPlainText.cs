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
/// HTML and Outlook MSO comments, elements marked <c>data-skip-in-text="true"</c> or <c>hidden</c> (except
/// <c>hidden="until-found"</c>), and hidden preheader blocks (<c>display:none</c> or <c>mso-hide:all</c>). Preserves
/// headings, paragraphs, blockquotes, ordered and unordered lists, preformatted blocks, RTL/LTR Unicode text, and
/// readable <c>Label (url)</c> links.
/// </remarks>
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

        public bool TryGetAttribute(string name, out string value)
        {
            foreach (var attribute in Attributes)
            {
                if (string.Equals(attribute.Name, name, StringComparison.Ordinal))
                {
                    value = attribute.DecodedValue;
                    return true;
                }
            }

            value = string.Empty;
            return false;
        }

        public bool HasAttribute(string name) => TryGetAttribute(name, out _);
    }

    private sealed class OpenBlock(BlockSpec spec)
    {
        public BlockSpec Spec { get; } = spec;

        public bool HasContent { get; set; }

        public bool PrefixFirstUsed { get; set; }
    }

    private sealed class AnchorState(string rawHref, string displayHref)
    {
        public string RawHref { get; } = rawHref;

        public string DisplayHref { get; } = displayHref;

        public StringBuilder Text { get; } = new();

        public bool HasTrailingSpace { get; set; }
    }

    private sealed class PlainTextWriter
    {
        private readonly StringBuilder _output = new();
        private readonly List<OpenBlock> _blocks = [new(new BlockSpec(0, 0))];
        private readonly List<OpenBlock> _activePrefixes = [];
        private readonly List<AnchorState> _activeAnchors = [];
        private int _pendingBreaks;
        private int _pendingExplicitNewlines;
        private bool _pendingSpace;

        public void OpenBlock(BlockSpec spec)
        {
            var block = new OpenBlock(spec);
            _blocks.Add(block);
            if (spec.Prefix is not null)
            {
                _activePrefixes.Add(block);
            }
        }

        public void CloseBlock()
        {
            var block = _blocks[^1];
            _blocks.RemoveAt(_blocks.Count - 1);
            if (block.Spec.Prefix is not null)
            {
                _activePrefixes.RemoveAt(_activePrefixes.Count - 1);
            }

            if (block.HasContent)
            {
                _pendingBreaks = Math.Max(_pendingBreaks, block.Spec.Close);
                _pendingExplicitNewlines = 0;
                _pendingSpace = false;
            }
        }

        public void EnterAnchor(string rawHref, string displayHref)
        {
            _activeAnchors.Add(new AnchorState(rawHref, displayHref));
        }

        public void ExitAnchor()
        {
            var anchor = _activeAnchors[^1];
            _activeAnchors.RemoveAt(_activeAnchors.Count - 1);

            var anchorText = anchor.Text.ToString().Trim();
            var trailingSpace = anchor.HasTrailingSpace;

            if (anchorText.Length == 0)
            {
                WriteWord(anchor.DisplayHref, recordInAnchor: false);
                if (trailingSpace)
                {
                    WriteSpace();
                }
            }
            else if (
                !string.Equals(anchorText, anchor.DisplayHref, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(anchorText, anchor.RawHref, StringComparison.OrdinalIgnoreCase)
            )
            {
                // Keep (url) attached to the anchor label rather than consuming a trailing <br> or block break inside <a>.
                var savedBreaks = _pendingBreaks;
                var savedExplicitNewlines = _pendingExplicitNewlines;
                _pendingBreaks = 0;
                _pendingExplicitNewlines = 0;
                _pendingSpace = true;

                WriteWord($"({anchor.DisplayHref})", recordInAnchor: false);

                _pendingBreaks = Math.Max(_pendingBreaks, savedBreaks);
                _pendingExplicitNewlines = Math.Max(_pendingExplicitNewlines, savedExplicitNewlines);
                if (trailingSpace && _pendingBreaks == 0 && _pendingExplicitNewlines == 0)
                {
                    WriteSpace();
                }
            }
        }

        public void WriteLineBreak()
        {
            _pendingSpace = false;
            if (_output.Length > 0 && _blocks[^1].HasContent)
            {
                _pendingExplicitNewlines++;
            }

            foreach (var anchor in _activeAnchors)
            {
                if (anchor.Text.Length > 0)
                {
                    anchor.Text.Append('\n');
                    anchor.HasTrailingSpace = false;
                }
            }
        }

        public void WriteSpace()
        {
            _pendingSpace = true;
            foreach (var anchor in _activeAnchors)
            {
                anchor.HasTrailingSpace = true;
            }
        }

        public void WriteWord(string value, bool recordInAnchor = true)
        {
            if (value.Length == 0)
            {
                return;
            }

            // Walk back only across blocks that have not emitted content yet (each block transitions at most once).
            var firstUnemitted = _blocks.Count;
            var openBreaks = 0;
            for (var i = _blocks.Count - 1; i >= 0; i--)
            {
                if (_blocks[i].HasContent)
                {
                    break;
                }

                firstUnemitted = i;
                if (_blocks[i].Spec.Open > openBreaks)
                {
                    openBreaks = _blocks[i].Spec.Open;
                }
            }

            var totalBreaks = Math.Max(_pendingBreaks, openBreaks);
            if (_pendingExplicitNewlines > totalBreaks)
            {
                totalBreaks = _pendingExplicitNewlines;
            }

            if (_output.Length == 0)
            {
                _EmitLinePrefixes(emitForUnemitted: true);
            }
            else if (totalBreaks > 0)
            {
                _output.Append('\n');
                for (var b = 1; b < totalBreaks; b++)
                {
                    _EmitLinePrefixes(emitForUnemitted: false);
                    _output.Append('\n');
                }

                _EmitLinePrefixes(emitForUnemitted: true);
            }
            else if (_pendingSpace && _output[^1] != '\n')
            {
                _output.Append(' ');
                if (recordInAnchor)
                {
                    foreach (var anchor in _activeAnchors)
                    {
                        if (anchor.Text.Length > 0)
                        {
                            anchor.Text.Append(' ');
                        }
                    }
                }
            }

            for (var i = firstUnemitted; i < _blocks.Count; i++)
            {
                _blocks[i].HasContent = true;
            }

            _pendingBreaks = 0;
            _pendingExplicitNewlines = 0;
            _pendingSpace = false;

            if (_activePrefixes.Count == 0 || !value.Contains('\n', StringComparison.Ordinal))
            {
                _output.Append(value);
            }
            else
            {
                var start = 0;
                while (true)
                {
                    var relativeNl = value.AsSpan(start).IndexOf('\n');
                    if (relativeNl < 0)
                    {
                        _output.Append(value, start, value.Length - start);
                        break;
                    }

                    _output.Append(value, start, relativeNl);
                    _output.Append('\n');
                    _EmitLinePrefixes(emitForUnemitted: true);
                    start += relativeNl + 1;
                }
            }

            if (recordInAnchor)
            {
                foreach (var anchor in _activeAnchors)
                {
                    anchor.Text.Append(value);
                    anchor.HasTrailingSpace = false;
                }
            }
        }

        public override string ToString() => _output.ToString().Trim('\n');

        private void _EmitLinePrefixes(bool emitForUnemitted)
        {
            foreach (var block in _activePrefixes)
            {
                if (!emitForUnemitted && !block.HasContent)
                {
                    continue;
                }

                var prefix = block.Spec.Prefix!.Value;
                if (!block.PrefixFirstUsed)
                {
                    _output.Append(prefix.First);
                    block.PrefixFirstUsed = true;
                }
                else
                {
                    _output.Append(prefix.Rest);
                }
            }
        }
    }

    private sealed class OrderedListState(Int128 next, Int128 step, int prefixLength)
    {
        public Int128 Next { get; set; } = next;

        public Int128 Step { get; } = step;

        public int PrefixLength { get; } = prefixLength;
    }

    private sealed class WalkFrame(
        HtmlNode? parent,
        IReadOnlyList<HtmlNode> children,
        bool inPre,
        bool openedBlock,
        bool openedAnchor,
        OrderedListState? orderedList
    )
    {
        public HtmlNode? Parent { get; } = parent;

        public IReadOnlyList<HtmlNode> Children { get; } = children;

        public int Index { get; set; }

        public bool InPre { get; } = inPre;

        public bool OpenedBlock { get; } = openedBlock;

        public bool OpenedAnchor { get; } = openedAnchor;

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
        ["body"] = new(2, 2),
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

    private static readonly FrozenSet<string> _ListScopeBarriers = FrozenSet.ToFrozenSet(
        [
            "ul",
            "ol",
            "dl",
            "table",
            "tbody",
            "thead",
            "tfoot",
            "tr",
            "td",
            "th",
            "caption",
            "body",
            "html",
            "template",
            "svg",
            "math",
        ],
        StringComparer.Ordinal
    );

    private static readonly FrozenSet<string> _TableCellScopeBarriers = FrozenSet.ToFrozenSet(
        ["tr", "tbody", "thead", "tfoot", "table", "caption", "body", "html", "template", "svg", "math"],
        StringComparer.Ordinal
    );

    private static readonly FrozenSet<string> _TableRowScopeBarriers = FrozenSet.ToFrozenSet(
        ["tbody", "thead", "tfoot", "table", "caption", "body", "html", "template", "svg", "math"],
        StringComparer.Ordinal
    );

    private static readonly FrozenSet<string> _TableScopeBarriers = FrozenSet.ToFrozenSet(
        ["table", "body", "html", "template", "svg", "math"],
        StringComparer.Ordinal
    );

    private static readonly FrozenSet<string> _ParagraphScopeBarriers = FrozenSet.ToFrozenSet(
        [
            "ul",
            "ol",
            "li",
            "dl",
            "dt",
            "dd",
            "table",
            "tbody",
            "thead",
            "tfoot",
            "tr",
            "td",
            "th",
            "caption",
            "div",
            "blockquote",
            "section",
            "article",
            "aside",
            "header",
            "footer",
            "main",
            "nav",
            "form",
            "body",
            "html",
            "template",
            "svg",
            "math",
        ],
        StringComparer.Ordinal
    );

    private static readonly FrozenSet<string> _BlockEndTagBarriers = FrozenSet.ToFrozenSet(
        ["table", "tbody", "thead", "tfoot", "tr", "td", "th", "caption", "body", "html", "template", "svg", "math"],
        StringComparer.Ordinal
    );

    private static readonly FrozenSet<string> _InlineEndTagBarriers = FrozenSet.ToFrozenSet(
        [
            "ul",
            "ol",
            "li",
            "dl",
            "dt",
            "dd",
            "table",
            "tbody",
            "thead",
            "tfoot",
            "tr",
            "td",
            "th",
            "caption",
            "body",
            "html",
            "template",
            "svg",
            "math",
        ],
        StringComparer.Ordinal
    );

    /// <summary>Converts rendered HTML markup into clean plain text.</summary>
    /// <param name="html">The rendered HTML document or fragment.</param>
    /// <param name="options">Optional conversion settings; defaults to <see cref="HtmlPlainTextOptions.Default"/>.</param>
    /// <returns>The derived plain-text string with LF (<c>\n</c>) line endings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="html"/> is <see langword="null"/>.</exception>
    public static string Convert(string html, HtmlPlainTextOptions? options = null)
    {
        Argument.IsNotNull(html);

        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var resolvedOptions = options ?? HtmlPlainTextOptions.Default;
        var rootChildren = _BuildTree(HtmlTokenizer.Tokenize(html));

        var writer = new PlainTextWriter();
        var stack = new List<WalkFrame>
        {
            new(parent: null, rootChildren, inPre: false, openedBlock: false, openedAnchor: false, orderedList: null),
        };

        while (stack.Count > 0)
        {
            var frame = stack[^1];
            if (frame.Index >= frame.Children.Count)
            {
                stack.RemoveAt(stack.Count - 1);
                _ExitElement(frame, writer);
                continue;
            }

            var node = frame.Children[frame.Index];
            frame.Index++;
            _EnterNode(node, frame, stack, writer, resolvedOptions);
        }

        return writer.ToString();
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
                        var openTag = openElements[i].TagName!;
                        if (string.Equals(openTag, token.Value, StringComparison.Ordinal))
                        {
                            openElements.RemoveRange(i, openElements.Count - i);
                            break;
                        }

                        if (_IsEndTagBarrier(openTag, token.Value))
                        {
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

        if (incomingTag is "li")
        {
            if (!_CloseUpTo(openElements, static tag => tag is "li", _ListScopeBarriers))
            {
                _CloseUpTo(openElements, static tag => tag is "p", _ParagraphScopeBarriers);
            }

            return;
        }

        if (incomingTag is "dt" or "dd")
        {
            if (!_CloseUpTo(openElements, static tag => tag is "dt" or "dd", _ListScopeBarriers))
            {
                _CloseUpTo(openElements, static tag => tag is "p", _ParagraphScopeBarriers);
            }

            return;
        }

        if (incomingTag is "td" or "th")
        {
            _CloseUpTo(openElements, static tag => tag is "td" or "th", _TableCellScopeBarriers);
            return;
        }

        if (incomingTag is "tr")
        {
            _CloseUpTo(openElements, static tag => tag is "tr", _TableRowScopeBarriers);
            return;
        }

        if (incomingTag is "tbody" or "thead" or "tfoot")
        {
            _CloseUpTo(openElements, static tag => tag is "tbody" or "thead" or "tfoot", _TableScopeBarriers);
            return;
        }

        if (incomingTag is "p" or "ul" or "ol" || _TagBlocks.ContainsKey(incomingTag))
        {
            _CloseUpTo(openElements, static tag => tag is "p", _ParagraphScopeBarriers);
        }
    }

    private static bool _CloseUpTo(List<HtmlNode> openElements, Func<string, bool> isTarget, FrozenSet<string> barriers)
    {
        for (var i = openElements.Count - 1; i >= 1; i--)
        {
            var tag = openElements[i].TagName!;
            if (isTarget(tag))
            {
                openElements.RemoveRange(i, openElements.Count - i);
                return true;
            }

            if (barriers.Contains(tag))
            {
                return false;
            }
        }

        return false;
    }

    private static bool _IsEndTagBarrier(string openTag, string endTag)
    {
        return endTag switch
        {
            "html" => false,
            "body" => openTag is "html",
            "table" => openTag is "body" or "html" or "template" or "svg" or "math",
            "tbody" or "thead" or "tfoot" => _TableScopeBarriers.Contains(openTag),
            "tr" => _TableRowScopeBarriers.Contains(openTag),
            "td" or "th" => _TableCellScopeBarriers.Contains(openTag),
            "ol" or "ul" or "dl" => openTag
                is "table"
                    or "tbody"
                    or "thead"
                    or "tfoot"
                    or "tr"
                    or "td"
                    or "th"
                    or "caption"
                    or "body"
                    or "html"
                    or "template"
                    or "svg"
                    or "math",
            "li" or "dt" or "dd" => _ListScopeBarriers.Contains(openTag),
            _ when _TagBlocks.ContainsKey(endTag) => _BlockEndTagBarriers.Contains(openTag),
            _ => _InlineEndTagBarriers.Contains(openTag),
        };
    }

    private static void _EnterNode(
        HtmlNode node,
        WalkFrame frame,
        List<WalkFrame> stack,
        PlainTextWriter writer,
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
                    writer.WriteWord(normalized);
                }
            }
            else
            {
                _WriteCollapsedText(writer, decoded);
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
                    _WriteCollapsedText(writer, alt);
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
            var reversed = node.HasAttribute("reversed");
            Int128 step = reversed ? -1 : 1;

            var itemCount = 0;
            if (node.Children is not null)
            {
                foreach (var child in node.Children)
                {
                    if (child.TagName is "li" && !_ShouldSkipElement(child))
                    {
                        itemCount++;
                    }
                }
            }

            var startAttr = node.GetAttribute("start")?.Trim();
            Int128 start =
                long.TryParse(startAttr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed
                : reversed ? itemCount
                : 1;

            var prefixLength = 0;
            var current = start;
            if (node.Children is not null)
            {
                foreach (var child in node.Children)
                {
                    if (child.TagName is not "li" || _ShouldSkipElement(child))
                    {
                        continue;
                    }

                    var valueAttr = child.GetAttribute("value")?.Trim();
                    var ordinal = long.TryParse(
                        valueAttr,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var parsedValue
                    )
                        ? (Int128)parsedValue
                        : current;

                    var len = ordinal.ToString(CultureInfo.InvariantCulture).Length + 2;
                    if (len > prefixLength)
                    {
                        prefixLength = len;
                    }

                    current = ordinal + step;
                }
            }

            var breaks = nested ? 1 : 2;
            blockSpec = new BlockSpec(breaks, breaks);
            orderedList = new OrderedListState(start, step, prefixLength);
        }
        else if (tagName is "li" && parentTag is "ol" && frame.OrderedList is not null)
        {
            var list = frame.OrderedList;
            var valueAttr = node.GetAttribute("value")?.Trim();
            var ordinal = long.TryParse(
                valueAttr,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var parsedValue
            )
                ? (Int128)parsedValue
                : list.Next;
            var prefix = $"{ordinal.ToString(CultureInfo.InvariantCulture)}. ".PadRight(list.PrefixLength);
            list.Next = ordinal + list.Step;
            blockSpec = new BlockSpec(1, 1, new BlockPrefix(prefix, new string(' ', list.PrefixLength)));
        }
        else if (tagName is "li")
        {
            blockSpec = new BlockSpec(1, 1, new BlockPrefix("- ", "  "));
        }

        if (blockSpec is { } openedSpec)
        {
            writer.OpenBlock(openedSpec);
        }

        var openedAnchor = false;
        if (tagName is "a" && options.PreserveLinks)
        {
            var rawHref = node.GetAttribute("href")?.Trim() ?? string.Empty;
            if (rawHref.Length > 0 && !rawHref.StartsWith('#', StringComparison.Ordinal))
            {
                writer.EnterAnchor(rawHref, _NormalizeDisplayHref(rawHref));
                openedAnchor = true;
            }
        }

        if (tagName is "hr")
        {
            if (!string.IsNullOrEmpty(options.DividerText))
            {
                writer.WriteWord(options.DividerText);
            }
        }
        else if (tagName is "br")
        {
            writer.WriteLineBreak();
        }

        stack.Add(
            new WalkFrame(
                node,
                node.Children ?? [],
                frame.InPre || tagName is "pre",
                blockSpec.HasValue,
                openedAnchor,
                orderedList
            )
        );
    }

    private static void _ExitElement(WalkFrame frame, PlainTextWriter writer)
    {
        if (frame.OpenedAnchor)
        {
            writer.ExitAnchor();
        }

        if (frame.OpenedBlock)
        {
            writer.CloseBlock();
        }
    }

    private static void _WriteCollapsedText(PlainTextWriter writer, string text)
    {
        var i = 0;
        var length = text.Length;

        while (i < length)
        {
            var ch = text[i];
            if (ch == '\u200B')
            {
                // Strip zero-width space wrap hints without introducing visible spaces inside words, URLs, or codes.
                i++;
                continue;
            }

            if (_IsCollapsibleWhitespace(ch))
            {
                while (i < length && _IsCollapsibleWhitespace(text[i]))
                {
                    i++;
                }

                writer.WriteSpace();
            }
            else
            {
                var wordStart = i;
                while (i < length && !_IsCollapsibleWhitespace(text[i]) && text[i] != '\u200B')
                {
                    i++;
                }

                writer.WriteWord(text[wordStart..i]);
            }
        }
    }

    private static bool _IsCollapsibleWhitespace(char ch) => ch is ' ' or '\t' or '\n' or '\r' or '\f' or '\u00A0';

    private static bool _ShouldSkipElement(HtmlNode node)
    {
        var skipAttr = node.GetAttribute("data-skip-in-text");
        if (string.Equals(skipAttr?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (
            node.TryGetAttribute("hidden", out var hiddenValue)
            && !string.Equals(hiddenValue.Trim(), "until-found", StringComparison.OrdinalIgnoreCase)
        )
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
        foreach (var declaration in CssScanner.ParseDeclarations(style))
        {
            if (
                (
                    string.Equals(declaration.Property, "display", StringComparison.OrdinalIgnoreCase)
                    && _ValueStartsWithKeyword(declaration.Value, "none")
                )
                || (
                    string.Equals(declaration.Property, "mso-hide", StringComparison.OrdinalIgnoreCase)
                    && _ValueStartsWithKeyword(declaration.Value, "all")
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
}
