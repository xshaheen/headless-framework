// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Api.MinimalApi.SourceGenerator;
using Headless.Api.MinimalApi.SourceGenerator.Validation;
using Headless.Primitives;
using Mediator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Tests;

internal static class GeneratorTestHelper
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> _References = new(() =>
        GeneratorCompilation.LoadedAssemblyReferences(
            typeof(IEndpointGroup).Assembly,
            typeof(IEndpointRouteBuilder).Assembly,
            typeof(IEndpointConventionBuilder).Assembly,
            typeof(EndpointRouteBuilderExtensions).Assembly,
            typeof(RouteData).Assembly,
            typeof(TypedResults).Assembly,
            typeof(Result).Assembly,
            typeof(ISender).Assembly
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

    /// <summary>Runs the endpoint handler analyzer over a source that must compile.</summary>
    public static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        string source,
        CancellationToken cancellationToken
    )
    {
        var compilation = CreateCompilation("Orders.Api", [("Orders.cs", source)]);
        compilation
            .GetDiagnostics(cancellationToken)
            .Where(diagnostic => diagnostic.Severity is DiagnosticSeverity.Error)
            .Should()
            .BeEmpty();

        return await compilation
            .WithAnalyzers([new RawResultEndpointAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(cancellationToken);
    }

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
