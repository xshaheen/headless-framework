// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.Generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace Tests;

/// <summary>
/// Builds several projects as a solution does: the generator runs in each one, and the host sees only the reference
/// assembly of the others, which has their attributes and no method bodies.
/// </summary>
internal static class HostTestProjects
{
    private const string _Usings = """
        global using System;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Headless.Hosting;
        global using Headless.Jobs;
        global using Headless.Mediator;
        global using Headless.Primitives;
        global using Headless.Messaging;
        global using Microsoft.Extensions.DependencyInjection;

        """;

    /// <summary>A request handler, the shortest class that gives a project a module.</summary>
    public static string Handler(string request, string name = "Handler", string accessibility = "public") => $$"""
        {{accessibility}} sealed class {{name}} : IRequestHandler<{{request}}>
        {
            public ValueTask<Result> HandleAsync({{request}} request, CancellationToken cancellationToken) => default;
        }
        """;

    /// <summary>Builds a referenced project and returns its reference assembly.</summary>
    public static MetadataReference Library(
        string name,
        string source,
        IEnumerable<MetadataReference>? references = null,
        string module = "public",
        AppModuleGenerator? generator = null,
        string? otherFile = null
    )
    {
        var compilation = Compile(name, source, references, OutputKind.DynamicallyLinkedLibrary, module);

        if (otherFile is not null)
        {
            var parsed = CSharpSyntaxTree.ParseText(otherFile, GeneratorCompilation.ParseOptions, name + ".Other.cs");
            compilation = compilation.AddSyntaxTrees(parsed);
        }

        GeneratorTestHelper.Run(compilation, out var output, generator);

        using var stream = new MemoryStream();
        var emitted = output.Emit(stream, options: new EmitOptions(metadataOnly: true, includePrivateMembers: false));
        emitted.Success.Should().BeTrue(string.Join(Environment.NewLine, emitted.Diagnostics));

        return MetadataReference.CreateFromImage(stream.ToArray(), filePath: name + ".dll");
    }

    /// <summary>What the build of the host reports, as the ID, a colon, and the message.</summary>
    public static IReadOnlyList<string> Host(
        string source,
        IEnumerable<MetadataReference>? references = null,
        string name = "Shop.Host",
        OutputKind kind = OutputKind.ConsoleApplication,
        string module = "public",
        AppModuleGenerator? generator = null,
        params string[] isTrue
    )
    {
        var driver = Drive(Compile(name, source, references, kind, module), out var output, generator, isTrue);
        output.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        return
        [
            .. driver
                .GetRunResult()
                .Diagnostics.Select(diagnostic =>
                    $"{diagnostic.Id}: {diagnostic.GetMessage(CultureInfo.InvariantCulture)}"
                ),
        ];
    }

    public static GeneratorDriver Drive(
        CSharpCompilation compilation,
        out Compilation output,
        AppModuleGenerator? generator = null,
        params string[] isTrue
    ) =>
        GeneratorCompilation
            .CreateTrackingDriver(generator ?? new AppModuleGenerator(), GeneratorTestHelper.Options(isTrue))
            .RunGeneratorsAndUpdateCompilation(compilation, out output, out _);

    public static CSharpCompilation Compile(
        string name,
        string source,
        IEnumerable<MetadataReference>? references,
        OutputKind kind,
        string module = "public"
    )
    {
        var compilation = GeneratorTestHelper.CreateCompilation(
            name,
            [("Usings.cs", _Usings), (name + ".cs", source)],
            module
        );

        // The generator runs in the test assembly too, so that assembly states facts that no project of a solution has.
        var testAssembly = compilation.References.Where(reference =>
            string.Equals(reference.Display, typeof(HostTestProjects).Assembly.Location, StringComparison.Ordinal)
        );

        return compilation
            .RemoveReferences(testAssembly)
            .AddReferences(references ?? [])
            .WithOptions(new CSharpCompilationOptions(kind, nullableContextOptions: NullableContextOptions.Enable));
    }
}
