// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;

namespace Headless.AppMap.Generator;

/// <summary>The text of the map, and what changed between two of them.</summary>
internal static class AppMapText
{
    private const string _Indent = "  ";

    private const string _Header = """
        # What this host and the projects it references declare, one line for each declaration.
        # The build writes it and fails when it is out of date. Update it with: dotnet build -p:UpdateAppMap=true

        """;

    /// <summary>
    /// The map. It holds no path, time, or hash, and its order is the order of the characters, so it changes only when a
    /// declaration does.
    /// </summary>
    public static string Write(IEnumerable<DeclaringProject> projects)
    {
        var text = new StringBuilder(Normalize(_Header));

        foreach (var project in projects.OrderBy(project => project.Name, StringComparer.Ordinal))
        {
            var lines = project.UnreadableFormat is { } format
                ? [$"declares in format {format}, which the Headless packages of this host cannot read"]
                : project.Facts.Select(FactText.Of).Order(StringComparer.Ordinal).ToList();

            if (lines.Count > 0)
            {
                text.Append('\n').Append(project.Name).Append('\n');
                text.AppendJoin("", lines.Select(line => $"{_Indent}{line}\n"));
            }
        }

        return text.ToString();
    }

    /// <summary>The same text with the line ending of the map, whatever Git or an editor made of it.</summary>
    public static string Normalize(string text) => text.ReplaceLineEndings("\n");

    /// <summary>
    /// The lines that only one of the two maps has, each with its project. A removed line starts with <c>-</c> and a new
    /// one with <c>+</c>. It is empty when only the order or the spacing differs.
    /// </summary>
    public static IReadOnlyList<string> Compare(string committed, string current)
    {
        var removed = _Declarations(committed);
        var added = _Declarations(current);

        foreach (var line in added.Where(removed.Remove).ToList())
        {
            added.Remove(line);
        }

        return
        [
            .. removed
                .Select(line => (line, sign: '-'))
                .Concat(added.Select(line => (line, sign: '+')))
                .OrderBy(change => change.line, StringComparer.Ordinal)
                .ThenBy(change => change.sign == '+')
                .Select(change => $"{change.sign} {change.line}"),
        ];
    }

    private static List<string> _Declarations(string map)
    {
        var declarations = new List<string>();
        var project = "";

        foreach (var line in map.Split('\n').Where(line => line.Length > 0 && line[0] != '#'))
        {
            if (line.StartsWith(_Indent, StringComparison.Ordinal))
            {
                declarations.Add($"{project}: {line.Trim()}");
            }
            else
            {
                project = line;
            }
        }

        return declarations;
    }
}
