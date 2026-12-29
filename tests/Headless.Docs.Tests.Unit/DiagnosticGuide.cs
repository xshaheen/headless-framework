// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;

namespace Tests;

/// <summary>Reads <c>docs/llms/diagnostics.md</c> into one section per rule.</summary>
internal static partial class DiagnosticGuide
{
    public const string Path = "docs/llms/diagnostics.md";

    private static readonly Lazy<IReadOnlyDictionary<string, string>> _Sections = new(_ReadSections);

    /// <summary>The body of each <c>## &lt;ID&gt;</c> section, keyed by rule ID.</summary>
    public static IReadOnlyDictionary<string, string> Sections => _Sections.Value;

    /// <summary>The fenced code blocks under the <c>**Wrong**</c> marker of a rule's section.</summary>
    public static IReadOnlyList<CodeBlock> Wrong(string id) => _Blocks(Sections[id], "**Wrong**", "**Right**");

    /// <summary>The fenced code blocks under the <c>**Right**</c> marker of a rule's section.</summary>
    public static IReadOnlyList<CodeBlock> Right(string id) => _Blocks(Sections[id], "**Right**", "**Suppress:**");

    private static IReadOnlyList<CodeBlock> _Blocks(string section, string from, string to)
    {
        var start = section.IndexOf(from, StringComparison.Ordinal);
        var end = section.IndexOf(to, StringComparison.Ordinal);

        return start < 0 || end < start
            ? []
            :
            [
                .. _Fence
                    .Matches(section[start..end])
                    .Select(match => new CodeBlock(match.Groups["language"].Value, match.Groups["code"].Value)),
            ];
    }

    private static Dictionary<string, string> _ReadSections()
    {
        var text = File.ReadAllText(RepositoryFiles.FullPath(Path)).ReplaceLineEndings("\n");
        var headings = _Heading.Matches(text);
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var i = 0; i < headings.Count; i++)
        {
            var start = headings[i].Index + headings[i].Length;
            var end = i + 1 < headings.Count ? headings[i + 1].Index : text.Length;

            // Add, not the indexer: a second section for one ID would take the anchor of neither.
            sections.Add(headings[i].Groups["id"].Value, text[start..end].Trim());
        }

        return sections;
    }

    [GeneratedRegex(
        @"^## (?<id>[A-Z]+\d+)$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _Heading { get; }

    [GeneratedRegex(
        @"^```(?<language>\w+)\n(?<code>.*?)^```$",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _Fence { get; }
}

internal sealed record CodeBlock(string Language, string Code);
