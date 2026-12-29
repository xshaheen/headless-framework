// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AppMap.Generator;
using Headless.Hosting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Tests;

/// <summary>A folder with the assemblies of an application, and a run of the tool over them as the build does it.</summary>
/// <remarks>The assemblies state their facts in source, so a test can state one that no generator writes yet.</remarks>
internal sealed class AppMapWorkspace : IDisposable
{
    private static readonly MetadataReference[] _Runtime =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path).StartsWith("System.", StringComparison.Ordinal))
            .Select(path => MetadataReference.CreateFromFile(path)),
    ];

    private readonly string _folder = Directory.CreateTempSubdirectory("headless app map ").FullName;
    private readonly List<string> _references = [];
    private string _host = "";

    public string MapPath => Path.Combine(_folder, "AppMap.txt");

    public string OutputPath => Path.Combine(_folder, "obj.AppMap.txt");

    public string Map => File.ReadAllText(MapPath);

    public string Output => File.ReadAllText(OutputPath);

    /// <summary>Compiles the project that the build is for.</summary>
    public AppMapWorkspace Host(string name, string source)
    {
        _host = Compile(name, source);

        return this;
    }

    /// <summary>Compiles a project that the host references.</summary>
    /// <param name="name">The assembly name.</param>
    /// <param name="source">What it states.</param>
    /// <param name="checks">The package with the attributes, when it is another version.</param>
    /// <param name="references">Additional assemblies this library references.</param>
    public AppMapWorkspace Library(string name, string source, string? checks = null, params string[] references)
    {
        _references.Add(Compile(name, source, checks, references));

        return this;
    }

    /// <summary>Hands the tool a reference that no compiler wrote.</summary>
    public AppMapWorkspace Reference(string path)
    {
        _references.Add(path);

        return this;
    }

    public AppMapWorkspace ReverseReferences()
    {
        _references.Reverse();

        return this;
    }

    /// <summary>Runs the tool. The text is what the build shows as its error.</summary>
    public (int ExitCode, string Text) Run(
        bool isUpdate = false,
        bool isApplication = true,
        string framework = "",
        string configuration = "Debug"
    )
    {
        var arguments = Path.Combine(_folder, $"{Guid.NewGuid():N}.rsp");
        File.WriteAllLines(
            arguments,
            [
                $"assembly={_host}",
                $"map={MapPath}",
                $"output={OutputPath}",
                "project=/src/Shop/Shop.Host.csproj",
                $"framework={framework}",
                $"configuration={configuration}",
                $"application={isApplication}",
                .. _references.Select(path => $"reference={path}"),
            ]
        );
        using var output = new StringWriter { NewLine = "\n" };
        var exitCode = AppMapTool.Run(arguments, isUpdate, output);

        return (exitCode, output.ToString());
    }

    public string Compile(string name, string source, string? checks = null, params string[] references)
    {
        var path = Path.Combine(_folder, name + ".dll");
        var result = CSharpCompilation
            .Create(
                name,
                [CSharpSyntaxTree.ParseText(source), CSharpSyntaxTree.ParseText("global using Headless.Hosting;")],
                [
                    .. _Runtime,
                    MetadataReference.CreateFromFile(checks ?? typeof(IModule).Assembly.Location),
                    .. references.Select(reference => MetadataReference.CreateFromFile(reference)),
                ],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            )
            .Emit(path);
        result.Success.Should().BeTrue(string.Join('\n', result.Diagnostics));

        return path;
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
