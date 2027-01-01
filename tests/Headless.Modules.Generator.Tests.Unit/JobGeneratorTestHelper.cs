// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Modules.Generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Runs the module generator over sources that declare jobs, against the real Jobs packages.</summary>
internal static class JobGeneratorTestHelper
{
    public const string JobsHintName = "AppModule.Jobs.g.cs";

    // Only the contracts and what they reference, never whatever else the test process loaded: a job project may hold no
    // more than this, so every test here also proves that its module compiles with it.
    private static readonly Lazy<ImmutableArray<MetadataReference>> _Contracts = new(() =>
        [
            .. _PlatformReferences(),
            .. _References(
                typeof(IModule).Assembly,
                typeof(JobAttribute).Assembly,
                typeof(Headless.Primitives.Result).Assembly,
                typeof(Headless.Reliability.FailurePolicy).Assembly
            ),
        ]
    );

    public static GeneratorDriver Run(string source)
    {
        return Run(source, out _);
    }

    public static GeneratorDriver Run(
        string source,
        out ImmutableArray<Diagnostic> compilationDiagnostics,
        params MetadataReference[] additionalReferences
    ) => Run([("Jobs.SourceGenerator.Tests.cs", source)], out compilationDiagnostics, additionalReferences);

    public static GeneratorDriver Run(
        IReadOnlyCollection<(string Path, string Source)> sources,
        out ImmutableArray<Diagnostic> compilationDiagnostics,
        params MetadataReference[] additionalReferences
    ) =>
        Run(
            CreateCompilation("Jobs.SourceGenerator.Tests", sources, additionalReferences),
            out _,
            out compilationDiagnostics
        );

    /// <summary>Runs the generator and returns the compilation that includes the generated source.</summary>
    public static GeneratorDriver Run(
        CSharpCompilation compilation,
        out Compilation outputCompilation,
        out ImmutableArray<Diagnostic> compilationDiagnostics
    )
    {
        var driver = CSharpGeneratorDriver
            .Create(
                [new AppModuleGenerator().AsSourceGenerator()],
                parseOptions: GeneratorCompilation.ParseOptions,
                optionsProvider: GeneratorTestHelper.Options()
            )
            .RunGeneratorsAndUpdateCompilation(compilation, out outputCompilation, out var generatorDiagnostics);
        compilationDiagnostics = outputCompilation.GetDiagnostics().AddRange(generatorDiagnostics);

        return driver;
    }

    /// <summary>Compiles <paramref name="source"/> with its generated module into a reference for another project.</summary>
    public static MetadataReference EmitReference(
        string assemblyName,
        string source,
        out ImmutableArray<Diagnostic> compilationDiagnostics,
        string module = "public"
    )
    {
        Run(
            CreateCompilation(assemblyName, [($"{assemblyName}.cs", source)], [], module),
            out var outputCompilation,
            out compilationDiagnostics
        );

        using var stream = new MemoryStream();
        var emitResult = outputCompilation.Emit(stream);
        emitResult.Success.Should().BeTrue(string.Join(Environment.NewLine, emitResult.Diagnostics));
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    /// <summary>
    /// A library compilation that references <c>Headless.Jobs.Abstractions</c> and what it needs, plus
    /// <paramref name="additionalReferences"/>.
    /// </summary>
    public static CSharpCompilation CreateCompilation(
        string assemblyName,
        IReadOnlyCollection<(string Path, string Source)> sources,
        IReadOnlyCollection<MetadataReference> additionalReferences,
        string module = "public"
    ) =>
        GeneratorTestHelper.DeclareModule(
            GeneratorCompilation.Create(assemblyName, sources, [.. _Contracts.Value, .. additionalReferences]),
            module
        );

    /// <summary>The jobs part of the module, or an empty string when the project has none.</summary>
    public static string JobsSource(GeneratorDriver driver) => _Source(driver, JobsHintName);

    /// <summary>What the project tells the builds that reference it, or an empty string when it tells nothing.</summary>
    public static string FactsSource(GeneratorDriver driver) => _Source(driver, "AppModule.Facts.g.cs");

    private static string _Source(GeneratorDriver driver, string hintName) =>
        driver
            .GetRunResult()
            .Results.Single()
            .GeneratedSources.SingleOrDefault(source =>
                string.Equals(source.HintName, hintName, StringComparison.Ordinal)
            )
            .SourceText?.ToString()
        ?? string.Empty;

    // The shared framework, which every project has.
    private static IEnumerable<MetadataReference> _PlatformReferences() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(path =>
                Path.GetFileName(path).StartsWith("System.", StringComparison.Ordinal)
                || Path.GetFileName(path) is "mscorlib.dll" or "netstandard.dll" or "Microsoft.CSharp.dll"
            )
            .Append(typeof(IServiceCollection).Assembly.Location)
            .Select(path => MetadataReference.CreateFromFile(path));

    private static IEnumerable<MetadataReference> _References(params System.Reflection.Assembly[] assemblies) =>
        assemblies.Select(assembly => MetadataReference.CreateFromFile(assembly.Location));
}
