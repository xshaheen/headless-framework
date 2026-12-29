// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.AppMap.Generator;

/// <summary>What <c>Headless.AppMap.targets</c> asks for, as a file with one <c>name=value</c> on each line.</summary>
/// <remarks>A path may hold every character but a line break, so nothing in it needs quotes.</remarks>
internal sealed record AppMapOptions
{
    /// <summary>The reference assembly of the project, or the compiled one when the project has none.</summary>
    public required string Assembly { get; init; }

    /// <summary>What the project compiles against, without the assemblies of .NET.</summary>
    public required IReadOnlyList<string> References { get; init; }

    /// <summary>The committed file.</summary>
    public required string Map { get; init; }

    /// <summary>Where to write the map of this build.</summary>
    public required string Output { get; init; }

    /// <summary>The project file, with its folder, so the command in the message works from every folder.</summary>
    public required string Project { get; init; }

    /// <summary>The target framework, when the project has several. Otherwise empty.</summary>
    public required string Framework { get; init; }

    /// <summary>The configuration of the build. A publish has another one than a build.</summary>
    public required string Configuration { get; init; }

    /// <summary>Whether the project is an executable and no test project.</summary>
    public required bool IsApplication { get; init; }

    public static AppMapOptions Read(string path)
    {
        var values = File.ReadLines(path)
            .Select(line => line.Split('=', 2))
            .Where(pair => pair.Length == 2)
            .ToLookup(pair => pair[0], pair => pair[1], StringComparer.Ordinal);

        return new AppMapOptions
        {
            Assembly = one("assembly"),
            References = [.. values["reference"]],
            Map = one("map"),
            Output = one("output"),
            Project = one("project"),
            Framework = one("framework"),
            Configuration = one("configuration"),
            IsApplication = string.Equals(one("application"), "true", StringComparison.OrdinalIgnoreCase),
        };

        string one(string name) => values[name].Single();
    }
}
