// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Text;
using Headless.Modules.SourceGenerator.DefinitionProviders;
using Headless.Modules.SourceGenerator.DomainEventHandlers;
using Headless.Modules.SourceGenerator.Endpoints;
using Headless.Modules.SourceGenerator.Jobs;
using Headless.Modules.SourceGenerator.Messaging;
using Headless.Modules.SourceGenerator.NeededClasses;
using Headless.Modules.SourceGenerator.Registrations;
using Headless.Modules.SourceGenerator.RequestHandlers;
using Headless.Modules.SourceGenerator.Validators;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Headless.Modules.SourceGenerator;

/// <summary>
/// Writes one <c>AppModule</c> per project, which registers everything the project declares, and the assembly attributes
/// that tell the host's build what that is.
/// </summary>
/// <remarks>
/// The generator holds no knowledge of a feature: each <see cref="ModuleSection"/> finds its own declarations and writes
/// its own file, so an edit that changes one section re-emits that file only. It runs in every project that reaches
/// <c>Headless.Checks</c>, and emits nothing where <c>GenerateHeadlessAppModule</c> is absent or <see langword="false"/> or where no
/// class has a role.
/// </remarks>
[Generator]
public sealed class AppModuleGenerator : IIncrementalGenerator
{
    /// <summary>The sections, in the order the module registers them. A new section is one entry here.</summary>
    internal static ImmutableArray<ModuleSection> Sections { get; } =
    [
        new EndpointSection(),
        new JobSection(),
        new MessagingSection(),
        new RequestHandlerSection(),
        new DomainEventHandlerSection(),
        new ValidatorSection(),
        new DefinitionProviderSection(),
        // Last, so that it sees what the other sections registered.
        new NeededClassSection(),
    ];

    private readonly ImmutableArray<ModuleSection> _sections;

    /// <summary>Creates the generator with every section.</summary>
    public AppModuleGenerator()
        : this(Sections) { }

    internal AppModuleGenerator(ImmutableArray<ModuleSection> sections)
    {
        _sections = sections;
    }

    /// <summary>Tracking names of the pipeline steps; tests assert these stay cached on unrelated edits.</summary>
    internal static class TrackingNames
    {
        public const string RoleClasses = nameof(RoleClasses);
        public const string HandRegistrations = nameof(HandRegistrations);
        public const string Module = nameof(Module);
        public const string Facts = nameof(Facts);
        public const string Diagnostics = nameof(Diagnostics);

        /// <summary>The step that holds what the named section adds.</summary>
        public static string Output(string section) => section + "Output";

        /// <summary>The step that holds the source of the named section.</summary>
        public static string Source(string section) => section + "Source";
    }

    /// <summary>Registers the incremental pipeline.</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var request = context.AnalyzerConfigOptionsProvider.Select(
            static (options, _) => ModuleRequest.Read(options.GlobalOptions)
        );
        var isEnabled = request.Select(static (request, _) => request.IsEnabled);
        var assemblyName = context.CompilationProvider.SelectAssemblyName();
        var nameClash = context.CompilationProvider.Select(static (compilation, _) => NameClash.Find(compilation));
        var isNameFree = nameClash.Select(static (clash, _) => clash is null);

        var scan = new RoleScan(_sections.SelectMany(section => section.Roles));
        var roleClasses = context
            .SyntaxProvider.CreateSyntaxProvider(RoleScan.IsCandidate, scan.Parse)
            .WhereNotNull()
            .WithTrackingName(TrackingNames.RoleClasses);

        var handRegistrations = context
            .SyntaxProvider.CreateSyntaxProvider(HandRegistrationScan.IsCandidate, HandRegistrationScan.Parse)
            .SelectMany(static (registrations, _) => registrations)
            .Collect()
            .Select(static (registrations, _) => registrations.Distinct().ToEquatableArray())
            .WithTrackingName(TrackingNames.HandRegistrations);

        var sectionContext = new ModuleSectionContext(context, assemblyName, roleClasses, handRegistrations);
        var project = roleClasses
            .Select(static (roleClass, _) => roleClass.UnresolvedDependency)
            .WhereNotNull()
            .Collect()
            .Combine(isEnabled)
            .Combine(assemblyName)
            .Select(static (source, _) => ProjectModel.Start(source.Right, source.Left.Right ? source.Left.Left : []));

        foreach (var section in _sections)
        {
            var name = section.Name;
            var output = section
                .Build(sectionContext)
                .Combine(isEnabled)
                .Select(static (source, _) => source.Right ? source.Left : SectionOutput.Empty)
                .WithTrackingName(TrackingNames.Output(name));

            context.RegisterSourceOutput(
                output
                    .Combine(isNameFree)
                    .Select(static (source, _) => source.Right ? source.Left.Source : null)
                    .WithTrackingName(TrackingNames.Source(name)),
                (productionContext, source) => _AddSource(productionContext, $"{ModuleSource.ClassName}.{name}", source)
            );

            project = project.Combine(output).Select((source, _) => source.Left.With(name, source.Right));
        }

        context.RegisterSourceOutput(
            project
                .Combine(isNameFree)
                .Combine(request)
                .Select(
                    static (source, _) =>
                    {
                        var ((project, isNameFree), request) = source;

                        return isNameFree && project.Sections.Count > 0
                            ? ModuleSource.WriteModule(project.AssemblyName, project.Sections, request.IsInternal)
                            : null;
                    }
                )
                .WithTrackingName(TrackingNames.Module),
            static (productionContext, source) => _AddSource(productionContext, ModuleSource.ClassName, source)
        );

        context.RegisterSourceOutput(
            project
                .Combine(isNameFree)
                .Select(
                    // Without a section there is no module, so a type that has its name cannot clash with the facts.
                    static (source, _) =>
                        (source.Left.Sections.Count > 0 ? source.Right : source.Left.Facts.Count > 0)
                            ? ModuleSource.WriteFacts(
                                source.Left.AssemblyName,
                                hasModule: source.Left.Sections.Count > 0,
                                source.Left.Facts
                            )
                            : null
                )
                .WithTrackingName(TrackingNames.Facts),
            static (productionContext, source) =>
                _AddSource(productionContext, ModuleSource.ClassName + ".Facts", source)
        );

        context.RegisterDiagnosticsOutput(
            project
                .Combine(nameClash)
                .Select(
                    static (source, _) =>
                        source.Right is { } clash && source.Left.Sections.Count > 0
                            ? source.Left.Diagnostics.Append(clash).ToEquatableArray()
                            : source.Left.Diagnostics
                )
                .WithTrackingName(TrackingNames.Diagnostics)
        );

        context.RegisterDiagnosticsOutput(
            request.Select(
                static (request, _) =>
                    request.Diagnostic is { } diagnostic
                        ? new[] { diagnostic }.ToEquatableArray()
                        : EquatableArray<DiagnosticInfo>.Empty
            )
        );
    }

    private static void _AddSource(SourceProductionContext context, string name, string? source)
    {
        if (source is not null)
        {
            context.AddSource(name + ".g.cs", SourceText.From(source, Encoding.UTF8));
        }
    }

    /// <summary>What every section together adds to one project.</summary>
    private sealed record ProjectModel(
        string AssemblyName,
        EquatableArray<string> Sections,
        EquatableArray<ModuleFact> Facts,
        EquatableArray<DiagnosticInfo> Diagnostics
    )
    {
        public static ProjectModel Start(string assemblyName, IEnumerable<DiagnosticInfo> diagnostics) =>
            new(
                assemblyName,
                EquatableArray<string>.Empty,
                EquatableArray<ModuleFact>.Empty,
                diagnostics.ToEquatableArray()
            );

        public ProjectModel With(string section, SectionOutput output) =>
            this with
            {
                Sections = output.Source is null ? Sections : Sections.Append(section).ToEquatableArray(),
                Facts = output.Facts.Count == 0 ? Facts : Facts.Concat(output.Facts).ToEquatableArray(),
                Diagnostics =
                    output.Diagnostics.Count == 0
                        ? Diagnostics
                        : Diagnostics.Concat(output.Diagnostics).ToEquatableArray(),
            };
    }

    /// <summary>Finds a type of the project that already has the name of the generated module.</summary>
    private static class NameClash
    {
        public static DiagnosticInfo? Find(Compilation compilation)
        {
            var @namespace = NamespaceName.From(compilation.AssemblyName ?? string.Empty);
            // The assembly, not the compilation: a reference may hold the module of an assembly with a similar name.
            var existing = compilation.Assembly.GetTypeByMetadataName(
                $"{@namespace.Replace("@", "")}.{ModuleSource.ClassName}"
            );

            return existing is null
                ? null
                : DiagnosticInfo.Create(
                    DiagnosticDescriptors.ModuleNameTaken,
                    existing.Locations.FirstOrDefault(),
                    existing.ToDisplayString()
                );
        }
    }
}
