// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Finds the repository checkout the test runs from, and the C# sources under its <c>src/</c>.</summary>
internal static class RepositoryFiles
{
    private static readonly Lazy<string> _Root = new(_FindRoot);

    public static string Root => _Root.Value;

    /// <summary>Every <c>.cs</c> file under <c>src/</c>, build output excluded.</summary>
    public static IEnumerable<string> SourceFiles()
    {
        var src = Path.Combine(Root, "src");

        return Directory
            .EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(path =>
            {
                var relative = Path.GetRelativePath(src, path).Replace('\\', '/');

                return !relative.Contains("/bin/", StringComparison.Ordinal)
                    && !relative.Contains("/obj/", StringComparison.Ordinal);
            });
    }

    /// <summary>The path of <paramref name="path"/> relative to the repository root, with forward slashes.</summary>
    public static string Relative(string path) => Path.GetRelativePath(Root, path).Replace('\\', '/');

    private static string _FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "headless-framework.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException(
                "Could not locate the repository root from the test output directory."
            );
    }
}
