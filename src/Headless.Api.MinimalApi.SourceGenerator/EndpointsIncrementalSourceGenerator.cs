// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Api.MinimalApi.SourceGenerator.Emitting;
using Headless.Api.MinimalApi.SourceGenerator.Parsing;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Headless.Api.MinimalApi.SourceGenerator;

/// <summary>
/// Roslyn incremental source generator that finds the types implementing <c>IEndpointGroup</c> and emits one
/// <c>EndpointsModule</c> per assembly, which maps them all.
/// </summary>
/// <remarks>
/// A group carries no attribute, so candidates are filtered by the simple name in their base list before any symbol is
/// read. Each is reduced to a value-equal model, so later steps are skipped when an edit does not change what they
/// produce. Diagnostics are reported separately, so reporting never forces source to be re-emitted.
/// </remarks>
[Generator]
public sealed class EndpointsIncrementalSourceGenerator : IIncrementalGenerator
{
    /// <summary>Tracking names of the pipeline steps; tests assert these stay cached on unrelated edits.</summary>
    internal static class TrackingNames
    {
        public const string EndpointGroups = nameof(EndpointGroups);
        public const string AssemblyName = nameof(AssemblyName);
        public const string ModuleModel = nameof(ModuleModel);
        public const string Diagnostics = nameof(Diagnostics);
    }

    /// <summary>Registers the incremental pipeline.</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var groups = context
            .SyntaxProvider.CreateSyntaxProvider(EndpointGroupParser.IsCandidate, EndpointGroupParser.Parse)
            .WhereNotNull()
            .WithTrackingName(TrackingNames.EndpointGroups)
            .Collect();

        var assemblyName = context
            .CompilationProvider.SelectAssemblyName()
            .WithTrackingName(TrackingNames.AssemblyName);

        var moduleModel = groups
            .Combine(assemblyName)
            .Select(static (source, _) => EndpointsModuleModel.Create(source.Right, source.Left))
            .WithTrackingName(TrackingNames.ModuleModel);

        context.RegisterSourceOutput(moduleModel, static (productionContext, model) =>
        {
            if (model.GroupTypeNames.Count == 0)
            {
                return;
            }

            productionContext.AddSource(
                SourceGeneratorConstants.GeneratedFileName,
                SourceText.From(EndpointsModuleEmitter.Emit(model), Encoding.UTF8)
            );
        });

        context.RegisterDiagnosticsOutput(
            groups
                .Select(
                    static (source, _) =>
                        source
                            // Filter first: a file-local type can share its name with a group that maps.
                            .Where(group => group.Diagnostic is not null)
                            // A partial type can name the interface in several parts; one report is enough.
                            .GroupBy(group => group.TypeName, StringComparer.Ordinal)
                            .Select(parts => parts.First().Diagnostic!)
                            .ToEquatableArray()
                )
                .WithTrackingName(TrackingNames.Diagnostics)
        );
    }
}
