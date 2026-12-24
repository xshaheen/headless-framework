// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Enumeration;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Tests;

/// <summary>Serves repository files to a test, and refuses one that the test's project file does not declare.</summary>
/// <remarks>
/// <c>make affected</c> and the proof reuse keys know only what a project file declares. A test that reads any other
/// file does not run when that file changes, and an earlier pass stands in for it. A project declares a scan in
/// <c>&lt;RepositoryScans&gt;</c>, as patterns relative to the repository root, and a single file as a <c>None</c>
/// item. Its own files, and those of the projects it references directly, need no declaration. To use this class, link
/// it: <c>&lt;Compile Include="..\RepositoryFiles.cs" Link="RepositoryFiles.cs" /&gt;</c>.
/// </remarks>
internal static class RepositoryFiles
{
    // repository-root: the one place that looks for the root, so that every reader goes through the declared files
    private const string _RootMarker = "headless-framework.slnx";

    private static readonly string _ProjectName = typeof(RepositoryFiles).Assembly.GetName().Name!;
    private static readonly string _ProjectDirectory = $"tests/{_ProjectName}";
    private static readonly HashSet<string> _LinkedItems =
    [
        with(StringComparer.Ordinal),
        "None",
        "Content",
        "Compile",
        "EmbeddedResource",
        "AdditionalFiles",
    ];

    private static readonly Lazy<string> _Root = new(_FindRoot);
    private static readonly Lazy<Declarations> _Declared = new(_ReadDeclarations);

    /// <summary>
    /// The files that <paramref name="pattern"/> matches, relative to the repository root with forward slashes, build
    /// output excluded.
    /// </summary>
    /// <param name="pattern">One of the project's <c>&lt;RepositoryScans&gt;</c> patterns, exactly as declared.</param>
    public static IReadOnlyList<string> Scan(string pattern)
    {
        if (!_Declared.Value.Scans.Contains(pattern, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"{_ProjectName}.csproj does not declare '{pattern}' in <RepositoryScans>, so a change to a file it matches would not run this test."
            );
        }

        var start = string.Join('/', pattern.Split('/').TakeWhile(part => part.IndexOfAny(['*', '?']) < 0));
        var matcher = _ToRegex(pattern);

        var files = new FileSystemEnumerable<string>(
            Path.Combine(_Root.Value, start),
            static (ref entry) => entry.ToFullPath(),
            new EnumerationOptions { RecurseSubdirectories = true }
        )
        {
            ShouldIncludePredicate = static (ref entry) => !entry.IsDirectory,
            ShouldRecursePredicate = static (ref entry) => entry.FileName is not ("bin" or "obj" or "node_modules"),
        };

        var matches = files
            .Select(path => Path.GetRelativePath(_Root.Value, path).Replace('\\', '/'))
            .Where(file => matcher.IsMatch(file))
            .Order(StringComparer.Ordinal)
            .ToList();

        // A scan that finds nothing passes every assertion about its files.
        return matches.Count > 0
            ? matches
            : throw new InvalidOperationException($"No file in the repository matches '{pattern}'.");
    }

    /// <summary>The absolute path of <paramref name="file"/>, given relative to the repository root.</summary>
    public static string FullPath(string file)
    {
        return _Declared.Value.Files.Exists(pattern => pattern.IsMatch(file))
            ? Path.Combine(_Root.Value, file)
            : throw new InvalidOperationException(
                $"{_ProjectName}.csproj does not declare '{file}', so a change to it would not run this test. Add it as a None item, or its pattern to <RepositoryScans>."
            );
    }

    private static Declarations _ReadDeclarations()
    {
        var project = XDocument.Load(Path.Combine(_Root.Value, _ProjectDirectory, $"{_ProjectName}.csproj"));

        var scans = project.Descendants("RepositoryScans").SelectMany(element => _Split(element.Value)).ToList();

        var referenced = _Includes(project, static name =>
                string.Equals(name, "ProjectReference", StringComparison.Ordinal)
            )
            .Select(path => $"{path[..path.LastIndexOf('/', StringComparison.Ordinal)]}/**");

        IEnumerable<string> files =
        [
            $"{_ProjectDirectory}/**",
            .. referenced,
            .. _Includes(project, _LinkedItems.Contains),
            .. scans,
        ];

        return new(scans, [.. files.Select(_ToRegex)]);
    }

    /// <summary>The paths, relative to the repository root, that the project's items of the given names include.</summary>
    private static IEnumerable<string> _Includes(XDocument project, Func<string, bool> isItem)
    {
        return project
            .Descendants()
            .Where(element => isItem(element.Name.LocalName))
            .SelectMany(element => _Split(element.Attribute("Include")?.Value ?? string.Empty))
            .Where(include => !include.Contains("$(", StringComparison.Ordinal))
            .Select(include =>
            {
                var path = Path.Combine(_Root.Value, _ProjectDirectory, include.Replace('\\', '/'));

                return Path.GetRelativePath(_Root.Value, Path.GetFullPath(path)).Replace('\\', '/');
            });
    }

    private static string[] _Split(string value)
    {
        return value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Matches as MSBuild does: ** spans directories, while * and ? stay inside one name.</summary>
    private static Regex _ToRegex(string pattern)
    {
        var expression = Regex
            .Escape(pattern)
            .Replace(@"\*\*/", "(?:[^/]+/)*", StringComparison.Ordinal)
            .Replace(@"\*\*", ".*", StringComparison.Ordinal)
            .Replace(@"\*", "[^/]*", StringComparison.Ordinal)
            .Replace(@"\?", "[^/]", StringComparison.Ordinal);

        return new Regex($"^{expression}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    private static string _FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, _RootMarker)))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException(
                "Could not locate the repository root from the test output directory."
            );
    }

    private sealed record Declarations(List<string> Scans, List<Regex> Files);
}
