// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Headless.Modules.Generator.Registrations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.Generator.Jobs;

/// <summary>
/// Turns one <c>[Job]</c> class into a <see cref="JobResult"/>. All semantic work for a job happens here, so the
/// result is the only thing a later step sees.
/// </summary>
internal static class JobParser
{
    public static bool IsCandidate(SyntaxNode node, CancellationToken _) =>
        node is ClassDeclarationSyntax or RecordDeclarationSyntax;

    public static JobResult? Parse(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        if (
            context.TargetNode is not TypeDeclarationSyntax declaration
            || context.TargetSymbol is not INamedTypeSymbol classSymbol
            || context.Attributes.IsEmpty
        )
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var attribute = context.Attributes[0];
        var compilation = context.SemanticModel.Compilation;
        var diagnostics = new List<DiagnosticInfo>();
        var classIdentifier = declaration.Identifier;
        var attributeLocation = attribute.ApplicationSyntaxReference is { } syntaxReference
            ? syntaxReference.SyntaxTree.GetLocation(syntaxReference.Span)
            : classIdentifier.GetLocation();

        JobValidator.ValidateClass(classSymbol, classIdentifier, diagnostics);

        var argsType = _ResolveArgsType(compilation, classSymbol, out var implementsJob);
        if (!implementsJob)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(DiagnosticDescriptors.MissingJobInterface, attributeLocation, classSymbol.Name)
            );
        }
        else if (
            argsType is not null
            && !GeneratedCodeAccessibility.IsAccessible(compilation, argsType)
            && !UnresolvedDependency.HasErrorType(argsType)
        )
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    DiagnosticDescriptors.ClassAccessibility,
                    attributeLocation,
                    RoleTypeNames.InaccessiblePartOf(compilation, argsType).ToDisplayString(),
                    classSymbol.Name
                )
            );
        }

        var values = JobAttributeValues.Read(attribute);
        JobValidator.ValidateAttribute(values, classSymbol.Name, attributeLocation, diagnostics);
        if (values.FailurePolicy is { } failurePolicy)
        {
            JobValidator.ValidateFailurePolicy(
                compilation,
                failurePolicy,
                classSymbol.Name,
                attributeLocation,
                diagnostics
            );
        }

        var argsTypeName = argsType is null ? null : RoleTypeNames.Of(argsType);
        var (schema, example) = _DescribeRequest(
            argsType,
            classSymbol.Name,
            attributeLocation,
            diagnostics,
            cancellationToken
        );
        // A request the schema cannot describe only warns: the job still registers and runs.
        var job = diagnostics.Exists(static d => d.Descriptor.DefaultSeverity == DiagnosticSeverity.Error)
            ? null
            : new JobModel(
                RoleTypeNames.Of(classSymbol),
                // Jobs are top-level classes, so the namespace-qualified name keeps the invoker unique among the
                // jobs of the assembly, and the prefix keeps it apart from the members of the other sections.
                HandlerSymbols.ToMemberName("InvokeJob_", classSymbol.ToDisplayString()),
                argsTypeName,
                HandlerSymbols.GetDisposal(compilation, classSymbol),
                values.Identity!,
                values.CronExpression,
                values.TimeZone,
                values.Culture,
                values.UICulture,
                values.Priority,
                values.MaxConcurrency,
                values.ClusterMaxConcurrency,
                values.OnMissedRun,
                values.MissedRunGraceSeconds,
                values.OnOverlap,
                values.TimeoutSeconds,
                values.ContractVersion,
                values.FailurePolicy is null ? null : RoleTypeNames.Of(values.FailurePolicy),
                schema,
                example
            );

        return new(
            job,
            values.Identity,
            argsTypeName,
            LocationInfo.From(attributeLocation),
            diagnostics.ToEquatableArray()
        );
    }

    private static (string? Schema, string? Example) _DescribeRequest(
        ITypeSymbol? argsType,
        string className,
        Location location,
        List<DiagnosticInfo> diagnostics,
        CancellationToken cancellationToken
    )
    {
        // An unresolved type is already a compiler error, so its shape is not reported on top of it.
        if (argsType is null or { TypeKind: TypeKind.Error })
        {
            return default;
        }

        if (RequestShapeReader.Read(argsType, out var refusal, cancellationToken) is { } document)
        {
            return (JsonSchema2020Emitter.Emit(document), JsonExampleWriter.Write(document));
        }

        diagnostics.Add(
            DiagnosticInfo.Create(
                refusal.IsConverter
                    ? DiagnosticDescriptors.CustomRequestConverter
                    : DiagnosticDescriptors.UnrepresentableRequest,
                location,
                className,
                refusal.TypeName
            )
        );

        return default;
    }

    /// <summary>
    /// Returns the <c>TArgs</c> of the class's single <c>IJob&lt;TArgs&gt;</c>, or <see langword="null"/> for an
    /// <c>IJob</c> class. A class that implements neither, or more than one, is not a job: one class has one entry
    /// point, and scheduling resolves a job from exactly one argument type or class.
    /// </summary>
    private static ITypeSymbol? _ResolveArgsType(
        Compilation compilation,
        INamedTypeSymbol classSymbol,
        out bool implementsJob
    )
    {
        var plainJob = compilation.GetTypeByMetadataName(SourceGeneratorConstants.JobInterfaceMetadataName);
        var genericJob = compilation.GetTypeByMetadataName(SourceGeneratorConstants.GenericJobInterfaceMetadataName);
        var implementsPlain =
            plainJob is not null && classSymbol.AllInterfaces.Contains(plainJob, SymbolEqualityComparer.Default);
        var genericImplementations = genericJob is null
            ? []
            : classSymbol
                .AllInterfaces.Where(type => SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, genericJob))
                .ToList();

        implementsJob = (implementsPlain ? 1 : 0) + genericImplementations.Count == 1;
        return implementsJob && genericImplementations.Count == 1 ? genericImplementations[0].TypeArguments[0] : null;
    }
}

/// <summary>The values of one <c>[Job]</c> attribute application, read without interpreting them.</summary>
/// <remarks>
/// The policy symbol never leaves the parser: the job model keeps only its name, so incremental caching compares values.
/// </remarks>
internal sealed record JobAttributeValues(
    string? Identity,
    string? CronExpression,
    string? TimeZone,
    string? Culture,
    string? UICulture,
    int Priority,
    int MaxConcurrency,
    int ClusterMaxConcurrency,
    int? OnMissedRun,
    int? MissedRunGraceSeconds,
    int? OnOverlap,
    int? TimeoutSeconds,
    string ContractVersion,
    ITypeSymbol? FailurePolicy
)
{
    public static JobAttributeValues Read(AttributeData attribute)
    {
        var identity =
            attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
        string? cronExpression = null;
        string? timeZone = null;
        string? culture = null;
        string? uiCulture = null;
        var priority = SourceGeneratorConstants.NormalJobPriority;
        var maxConcurrency = 0;
        var clusterMaxConcurrency = 0;
        var contractVersion = SourceGeneratorConstants.InitialContractVersion;

        // The recovery knobs are read only when actually written. That distinguishes "unset" (fall through to the
        // scheduler-wide default at creation) from "explicitly set to the framework default", which the property
        // getters cannot express because attribute arguments cannot be nullable value types.
        int? onMissedRun = null;
        int? missedRunGraceSeconds = null;
        int? onOverlap = null;
        int? timeoutSeconds = null;
        ITypeSymbol? failurePolicy = null;

        foreach (var named in attribute.NamedArguments)
        {
            var value = named.Value.Value;
            switch (named.Key)
            {
                case "Cron":
                    cronExpression = value as string;
                    break;
                case "TimeZone":
                    timeZone = value as string;
                    break;
                case "Culture":
                    culture = value as string;
                    break;
                case "UICulture":
                    uiCulture = value as string;
                    break;
                case "Priority" when value is int priorityValue:
                    priority = priorityValue;
                    break;
                case "MaxConcurrency" when value is int concurrencyValue:
                    maxConcurrency = concurrencyValue;
                    break;
                case "ClusterMaxConcurrency" when value is int clusterConcurrencyValue:
                    clusterMaxConcurrency = clusterConcurrencyValue;
                    break;
                case "ContractVersion":
                    contractVersion = value as string ?? string.Empty;
                    break;
                case "OnMissedRun" when value is int missedRunValue:
                    onMissedRun = missedRunValue;
                    break;
                case "MissedRunGraceSeconds" when value is int graceValue:
                    missedRunGraceSeconds = graceValue;
                    break;
                case "OnOverlap" when value is int overlapValue:
                    onOverlap = overlapValue;
                    break;
                case "TimeoutSeconds" when value is int timeoutValue:
                    timeoutSeconds = timeoutValue;
                    break;
                // An unresolved type is already a compiler error at the attribute, so it is not reported again.
                case "FailurePolicy" when value is ITypeSymbol { TypeKind: not TypeKind.Error } policyValue:
                    failurePolicy = policyValue;
                    break;
            }
        }

        return new(
            identity,
            cronExpression,
            timeZone,
            culture,
            uiCulture,
            priority,
            maxConcurrency,
            clusterMaxConcurrency,
            onMissedRun,
            missedRunGraceSeconds,
            onOverlap,
            timeoutSeconds,
            contractVersion,
            failurePolicy
        );
    }
}
