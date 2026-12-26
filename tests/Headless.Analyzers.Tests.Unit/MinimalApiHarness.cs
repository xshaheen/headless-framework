// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Api;
using Headless.Primitives;
using Mediator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Tests;

/// <summary>Runs an analyzer over sources compiled against the real Minimal API packages.</summary>
internal static class MinimalApiHarness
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

    /// <summary>Runs <paramref name="analyzer"/> over <paramref name="source"/>, which must compile.</summary>
    public static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        DiagnosticAnalyzer analyzer,
        string source,
        CancellationToken cancellationToken
    )
    {
        var compilation = GeneratorCompilation.Create("Orders.Api", [("Orders.cs", source)], _References.Value);
        compilation
            .GetDiagnostics(cancellationToken)
            .Where(diagnostic => diagnostic.Severity is DiagnosticSeverity.Error)
            .Should()
            .BeEmpty("test sources must compile before the analyzer runs");

        return await compilation.WithAnalyzers([analyzer]).GetAnalyzerDiagnosticsAsync(cancellationToken);
    }
}
