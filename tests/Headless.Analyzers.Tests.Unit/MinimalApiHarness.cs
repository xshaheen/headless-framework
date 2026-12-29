// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Api;
using Headless.Hosting;
using Headless.Idempotency;
using Headless.Mediator;
using Headless.Primitives;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>Runs an analyzer over sources compiled against the real Minimal API packages.</summary>
internal static class MinimalApiHarness
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> _References = new(() =>
        GeneratorCompilation.LoadedAssemblyReferences(
            typeof(IEndpointGroup).Assembly,
            typeof(IEndpointRouteBuilder).Assembly,
            typeof(IEndpointConventionBuilder).Assembly,
            typeof(WebApplication).Assembly,
            typeof(AuthAppBuilderExtensions).Assembly,
            typeof(AuthorizationAppBuilderExtensions).Assembly,
            typeof(CorsMiddlewareExtensions).Assembly,
            typeof(CorsPolicyBuilder).Assembly,
            typeof(OutputCacheApplicationBuilderExtensions).Assembly,
            typeof(ResponseCachingExtensions).Assembly,
            typeof(ResponseCompressionBuilderExtensions).Assembly,
            typeof(SetupApiTenancy).Assembly,
            typeof(HttpIdempotencyApplicationBuilderExtensions).Assembly,
            typeof(EndpointRouteBuilderExtensions).Assembly,
            typeof(RouteData).Assembly,
            typeof(TypedResults).Assembly,
            typeof(Result).Assembly,
            typeof(ISender).Assembly,
            typeof(IModule).Assembly,
            typeof(IServiceCollection).Assembly,
            typeof(IHostEnvironment).Assembly
        )
    );

    /// <summary>
    /// Runs <paramref name="analyzer"/> over <paramref name="source"/>, which must compile. Pass
    /// <paramref name="outputKind"/> for a source with top-level statements, which only an application can have.
    /// </summary>
    public static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        DiagnosticAnalyzer analyzer,
        string source,
        CancellationToken cancellationToken,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary
    )
    {
        var library = GeneratorCompilation.Create("Orders.Api", [("Orders.cs", source)], _References.Value);
        var compilation = library.WithOptions(library.Options.WithOutputKind(outputKind));
        compilation
            .GetDiagnostics(cancellationToken)
            .Where(diagnostic => diagnostic.Severity is DiagnosticSeverity.Error)
            .Should()
            .BeEmpty("test sources must compile before the analyzer runs");

        return await compilation.WithAnalyzers([analyzer]).GetAnalyzerDiagnosticsAsync(cancellationToken);
    }
}
