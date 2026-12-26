// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Modules.SourceGenerator.DefinitionProviders;
using Headless.Modules.SourceGenerator.Jobs;
using Headless.Modules.SourceGenerator.Registrations;
using Headless.Modules.SourceGenerator.Validators;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.NeededClasses;

/// <summary>
/// Registers the classes that have no role of their own and that a class with a role needs, and the job middleware that an
/// attribute names. Only a class that is safe as scoped is registered, and any other is reported.
/// </summary>
internal sealed class NeededClassSection : ModuleSection
{
    private const string _Name = "NeededClasses";
    private const string _FactKind = "service";
    private const string _ServiceDescriptor = "global::Microsoft.Extensions.DependencyInjection.ServiceDescriptor";

    // The roles whose classes the container constructs. A new role is one line.
    private static readonly ImmutableArray<RoleInterface> _Roles =
    [
        _Role("Headless.Mediator", "IRequestHandler`1"),
        _Role("Headless.Mediator", "IRequestHandler`2"),
        _Role("Headless.Mediator", "IRequestBehavior"),
        _Role("Headless.Domain", "IDomainEventHandler`1"),
        _Role("Headless.Jobs", "IJob"),
        _Role("Headless.Jobs", "IJob`1"),
        _Role("Headless.Messaging", "IConsume`1"),
        _Role("Headless.Messaging", "IConsumeBatch`1"),
        _Role("Headless.Messaging", "IRespond`2"),
        _Role("FluentValidation", "IValidator`1"),
        _Role("Headless.Permissions", "IPermissionDefinitionProvider", isSingleton: true),
        _Role("Headless.Settings", "ISettingDefinitionProvider", isSingleton: true),
        _Role("Headless.Features", "IFeatureDefinitionProvider", isSingleton: true),
    ];

    // The pipeline asks the container for a middleware as itself, so to a class that takes one it is a class like any other.
    private static readonly ImmutableArray<RoleInterface> _MiddlewareRoles =
    [
        _Role("Headless.Jobs", "IJobScheduleMiddleware"),
        _Role("Headless.Jobs", "IJobExecuteMiddleware"),
    ];

    /// <summary>Tracking names of the pipeline steps; tests assert these stay cached on unrelated edits.</summary>
    internal static class TrackingNames
    {
        public const string InjectedParameters = nameof(InjectedParameters);
        public const string NamedMiddleware = nameof(NamedMiddleware);
        public const string NeededClasses = nameof(NeededClasses);
    }

    public override string Name => _Name;

    public override ImmutableArray<RoleInterface> Roles { get; } = [.. _Roles, .. _MiddlewareRoles];

    public override IncrementalValueProvider<SectionOutput> Build(ModuleSectionContext context)
    {
        // [FromServices] says that a parameter of an endpoint or an action is a service. Without it a class may as well
        // be the body of the request, and registering it would change which of the two it is.
        var parameters = context
            .Generator.SyntaxProvider.ForAttributeWithMetadataName(
                "Microsoft.AspNetCore.Mvc.FromServicesAttribute",
                static (_, _) => true,
                static (context, _) => _ReadParameter(context.TargetSymbol)
            )
            .WhereNotNull()
            .WithTrackingName(TrackingNames.InjectedParameters)
            .CollectEquatable();

        // The attribute asks for the middleware, so the class it names is needed like one that a constructor takes.
        var middleware = JobSection
            .MiddlewareOf(context)
            .Select(static (results, _) => _ReadMiddleware(results))
            .WithTrackingName(TrackingNames.NamedMiddleware);

        // These two roles register a class as itself too, so a constructor that takes the class gets it.
        var held = context
            .RolesOf<Validator>()
            .Join(context.RolesOf<DefinitionProvider>())
            .Join(context.HandRegistrations)
            .Select(static (source, _) => _HeldAsThemselves(source.Left.Left, source.Left.Right, source.Right));

        return context
            .RolesOf<ClassNeeds>()
            .Join(parameters)
            .Join(middleware)
            .Select(
                static (source, _) => source.Left.Left.Concat(source.Left.Right).Concat(source.Right).ToEquatableArray()
            )
            .Join(context.HandRegistrations)
            .Join(held)
            .Join(context.Generator.CompilationProvider)
            .Select(
                static (source, cancellationToken) =>
                    NeededClassWalk.Run(
                        source.Right,
                        source.Left.Left.Left,
                        source.Left.Left.Right,
                        source.Left.Right,
                        _HasRole,
                        cancellationToken
                    )
            )
            .WithTrackingName(TrackingNames.NeededClasses)
            .Join(context.AssemblyName)
            .Select(static (source, _) => _Create(source.Right, source.Left));
    }

    private static EquatableArray<string> _HeldAsThemselves(
        EquatableArray<Validator> validators,
        EquatableArray<DefinitionProvider> providers,
        EquatableArray<HandRegistration> handRegistrations
    )
    {
        if (validators.Count + providers.Count == 0)
        {
            return EquatableArray<string>.Empty;
        }

        var byHand = handRegistrations.ToLookup(registration => registration.ClassName, StringComparer.Ordinal);

        return validators
            .Where(validator => ValidatorSection.IsRegistered(validator, byHand))
            .Select(validator => validator.ClassName)
            .Concat(
                providers
                    .Where(provider => DefinitionProviderSection.IsRegistered(provider, byHand))
                    .Select(provider => provider.ClassName)
            )
            .ToEquatableArray();
    }

    // IsConstructed stays false: the section that registers a class reports a parameter the build cannot resolve.
    private static RoleInterface _Role(string @namespace, string metadataName, bool isSingleton = false) =>
        new(@namespace, metadataName, IsConstructed: false, (candidate, _) =>
            ClassNeeds.Of(candidate.Type, candidate.Constructors, isSingleton)
        );

    private static bool _HasRole(INamedTypeSymbol type) =>
        type.AllInterfaces.Any(contract =>
            contract.ContainingType is null
            && _Roles.Any(role =>
                string.Equals(role.MetadataName, contract.MetadataName, StringComparison.Ordinal)
                && string.Equals(
                    role.Namespace,
                    contract.ContainingNamespace.ToDisplayString(),
                    StringComparison.Ordinal
                )
            )
        );

    // A class that is not accessible, or that is no middleware, has an error of its own at the attribute.
    private static EquatableArray<ClassNeeds> _ReadMiddleware(EquatableArray<MiddlewareResult> results) =>
        results
            .SelectMany(result => result.Declarations)
            .Where(declaration =>
                declaration is { IsAccessible: true, ImplementsInterface: true, OwnClassName: not null }
            )
            .Select(declaration => new ClassNeeds(
                ClassName: "",
                $"[Job{(declaration.IsSchedule ? "Schedule" : "Execute")}Middleware<{declaration.TypeDisplayName}>]",
                IsSingleton: false,
                new[] { declaration.OwnClassName! }.ToEquatableArray()
            ))
            .Distinct()
            .ToEquatableArray();

    private static ClassNeeds? _ReadParameter(ISymbol symbol) =>
        symbol is IParameterSymbol parameter
        && ClassNeeds.IsNeed(new ConstructorParameter(parameter), parameter.ContainingAssembly)
            ? new ClassNeeds(
                ClassName: "",
                parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Ordinary } method
                    ? method.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)
                    : parameter.Name,
                IsSingleton: false,
                new[] { ClassNames.MetadataNameOf((INamedTypeSymbol)parameter.Type) }.ToEquatableArray()
            )
            : null;

    private static SectionOutput _Create(string assemblyName, EquatableArray<NeededClass> all)
    {
        if (all.Count == 0)
        {
            return SectionOutput.Empty;
        }

        var registered = all.Where(needed => needed.Report is null).ToList();

        return new SectionOutput(
            registered.Count == 0 ? null : _Write(assemblyName, registered),
            registered.Select(needed => new ModuleFact(_FactKind, needed.TypeName)).ToEquatableArray(),
            all.Where(needed => needed.Report is not null).Select(needed => needed.Report!).ToEquatableArray()
        );
    }

    private static string _Write(string assemblyName, List<NeededClass> classes)
    {
        var writer = ModuleSource.OpenSection(assemblyName, _Name);

        writer.AppendLine("global::Headless.Hosting.ModuleServices.AddMissing(");
        writer.AppendLine("    services,");

        for (var index = 0; index < classes.Count; index++)
        {
            var type = classes[index].TypeName;
            writer.AppendLine(
                $"    {_ServiceDescriptor}.Scoped<{type}, {type}>(){(index == classes.Count - 1 ? "" : ",")}"
            );
        }

        writer.AppendLine(");");
        writer.CloseBracket();
        writer.CloseBracket();
        writer.CloseBracket();

        return writer.ToString();
    }
}
