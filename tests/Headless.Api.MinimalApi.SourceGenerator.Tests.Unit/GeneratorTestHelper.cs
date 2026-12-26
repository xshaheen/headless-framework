// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Api.MinimalApi.SourceGenerator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Tests;

internal static class GeneratorTestHelper
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> _References = new(() =>
        GeneratorCompilation.LoadedAssemblyReferences(
            typeof(IEndpointGroup).Assembly,
            typeof(IEndpointRouteBuilder).Assembly,
            typeof(IEndpointConventionBuilder).Assembly
        )
    );

    /// <summary>
    /// Runs the generator over one source file and returns its own result beside every diagnostic of the compilation that
    /// includes the generated source.
    /// </summary>
    public static GeneratorDriver Run(
        string source,
        out ImmutableArray<Diagnostic> compilationDiagnostics,
        string assemblyName = "Orders.Api"
    )
    {
        var result = _CreateDriver()
            .RunGeneratorsAndUpdateCompilation(
                CreateCompilation(assemblyName, [(assemblyName + ".cs", source)]),
                out var outputCompilation,
                out _
            );
        compilationDiagnostics = outputCompilation.GetDiagnostics();

        return result;
    }

    public static GeneratorDriver Run(CSharpCompilation compilation) => _CreateDriver().RunGenerators(compilation);

    /// <summary>Runs the generator and returns the compilation that includes the generated source.</summary>
    public static GeneratorDriver Run(CSharpCompilation compilation, out Compilation outputCompilation) =>
        _CreateDriver().RunGeneratorsAndUpdateCompilation(compilation, out outputCompilation, out _);

    public static CSharpCompilation CreateCompilation(
        string assemblyName,
        IReadOnlyCollection<(string Path, string Source)> sources
    ) => GeneratorCompilation.Create(assemblyName, sources, _References.Value);

    private static CSharpGeneratorDriver _CreateDriver() =>
        CSharpGeneratorDriver.Create(
            [new EndpointsIncrementalSourceGenerator().AsSourceGenerator()],
            parseOptions: GeneratorCompilation.ParseOptions
        );
}
