// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Jobs;

/// <summary>
/// Registers every <c>[Job]</c> class and every Jobs middleware attribute of the project. The module implements
/// <c>IJobsModule</c>, which the host's job registry reads when it is built.
/// </summary>
/// <remarks>
/// Declarations are found with <c>ForAttributeWithMetadataName</c> and reduced to value-equal models in their
/// transform, so every later step compares by value and is skipped when an edit does not change what it produces.
/// Diagnostics travel beside the models as <see cref="DiagnosticInfo"/>, so reporting never forces source to be written
/// again.
/// </remarks>
internal sealed class JobSection : ModuleSection
{
    /// <summary>Tracking names of the pipeline steps; tests assert these stay cached on unrelated edits.</summary>
    internal static class TrackingNames
    {
        public const string Jobs = nameof(Jobs);
        public const string ScheduleMiddleware = nameof(ScheduleMiddleware);
        public const string ExecuteMiddleware = nameof(ExecuteMiddleware);
        public const string ReferencedFunctions = nameof(ReferencedFunctions);
        public const string GenerationResult = nameof(GenerationResult);
        public const string RegistrationModel = nameof(RegistrationModel);
        public const string RegistrationSource = nameof(RegistrationSource);
    }

    public override string Name => JobsSourceEmitter.SectionName;

    public override IncrementalValueProvider<SectionOutput> Build(ModuleSectionContext context)
    {
        var generator = context.Generator;

        var jobs = generator
            .SyntaxProvider.ForAttributeWithMetadataName(
                SourceGeneratorConstants.JobAttributeMetadataName,
                JobParser.IsCandidate,
                JobParser.Parse
            )
            .WhereNotNull()
            .WithTrackingName(TrackingNames.Jobs);

        var middleware = MiddlewareOf(context);

        // The facts of the references are read only when some assembly middleware targets a job by identity, so an
        // edit in a project without such middleware never walks its references.
        var referencedFunctions = middleware
            .Select(
                static (results, _) =>
                    results.Any(result =>
                        result.Declarations.Any(declaration =>
                            declaration is { Placement: MiddlewarePlacement.Assembly, Function: not null }
                        )
                    )
            )
            .Combine(generator.CompilationProvider)
            .Select(
                static (pair, cancellationToken) =>
                    pair.Left
                        ? MiddlewareParser.GetReferencedFunctionNames(pair.Right, cancellationToken)
                        : EquatableArray<string>.Empty
            )
            .WithTrackingName(TrackingNames.ReferencedFunctions);

        var generation = jobs.Collect()
            .Combine(middleware)
            .Combine(referencedFunctions)
            .Combine(context.AssemblyName)
            .Select(
                static (source, _) =>
                    JobsRegistrationBuilder.Build(
                        source.Left.Left.Left,
                        source.Left.Left.Right,
                        source.Left.Right,
                        source.Right
                    )
            )
            .WithTrackingName(TrackingNames.GenerationResult);

        // Its own step, so an edit that only moves a reported job does not write the source again.
        var registration = generation
            .Select(static (result, _) => result.Model)
            .WithTrackingName(TrackingNames.RegistrationModel)
            .Select(static (model, _) => model is null ? null : JobsSourceEmitter.Emit(model))
            .WithTrackingName(TrackingNames.RegistrationSource);

        return registration
            .Combine(generation)
            .Select(
                static (source, _) =>
                    new SectionOutput(
                        source.Left,
                        source.Right.Model is { } model
                            ? JobsSourceEmitter.Facts(model)
                            : EquatableArray<ModuleFact>.Empty,
                        source.Right.Diagnostics
                    )
            );
    }

    /// <summary>
    /// Every middleware attribute of the project, on the assembly or on a job. <c>NeededClassSection</c> reads it too, to
    /// register the classes that the attributes name, so the two share one step.
    /// </summary>
    internal static IncrementalValueProvider<EquatableArray<MiddlewareResult>> MiddlewareOf(
        ModuleSectionContext context
    ) => context.Middleware ??= _FindMiddleware(context.Generator);

    private static IncrementalValueProvider<EquatableArray<MiddlewareResult>> _FindMiddleware(
        IncrementalGeneratorInitializationContext generator
    )
    {
        var schedule = generator
            .SyntaxProvider.ForAttributeWithMetadataName(
                SourceGeneratorConstants.ScheduleMiddlewareAttributeMetadataName,
                MiddlewareParser.IsCandidate,
                MiddlewareParser.Parse
            )
            .WithTrackingName(TrackingNames.ScheduleMiddleware);

        var execute = generator
            .SyntaxProvider.ForAttributeWithMetadataName(
                SourceGeneratorConstants.ExecuteMiddlewareAttributeMetadataName,
                MiddlewareParser.IsCandidate,
                MiddlewareParser.Parse
            )
            .WithTrackingName(TrackingNames.ExecuteMiddleware);

        return schedule
            .Collect()
            .Combine(execute.Collect())
            .Select(static (pair, _) => pair.Left.AddRange(pair.Right).ToEquatableArray());
    }
}
