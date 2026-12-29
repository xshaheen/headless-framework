// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Text;
using Headless.Generators;
using Headless.Modules.Generator.DefinitionKeys;
using Headless.Modules.Generator.DefinitionProviders;
using Headless.Modules.Generator.DomainEventHandlers;
using Headless.Modules.Generator.Endpoints;
using Headless.Modules.Generator.Host;
using Headless.Modules.Generator.Jobs;
using Headless.Modules.Generator.Messaging;
using Headless.Modules.Generator.Registrations;
using Headless.Modules.Generator.RequestHandlers;
using Headless.Modules.Generator.Validators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Headless.Modules.Generator;

/// <summary>
/// Completes the one class of a project that declares <c>IModule</c>, so it registers everything the project declares, and
/// writes the assembly attributes that tell the host's build what that is.
/// </summary>
/// <remarks>
/// The generator holds no knowledge of a feature: each <see cref="ModuleSection"/> finds its own declarations and writes
/// its own file, so an edit that changes one section re-emits that file only. It runs in every project that reaches
/// <c>Headless.Checks</c>. A project that declares no module gets no registration and no rule about one, but still states
/// what it adds, sends, and handles by hand, because the build of its host would report wrong errors without that. In a
/// host, <see cref="HostStep"/> then checks the attributes of every reference.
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
        new DefinitionKeySection(),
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
        public const string ProjectUses = nameof(ProjectUses);
        public const string DeclaredModules = nameof(DeclaredModules);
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
        var assemblyName = context.CompilationProvider.SelectAssemblyName();

        var syntax = new SyntaxScan(context);
        var roles = new RoleScan(_sections.SelectMany(section => section.Roles));
        var roleClasses = syntax.Find(RoleScan.IsCandidate, roles.Parse).WithTrackingName(TrackingNames.RoleClasses);

        var declared = syntax
            .Find(ModuleDeclarationScan.IsCandidate, ModuleDeclarationScan.Parse)
            .CollectEquatable()
            .Select(static (declarations, _) => ModuleDeclarationScan.Combine(declarations))
            .WithTrackingName(TrackingNames.DeclaredModules);
        var module = declared.Select(static (declared, _) => declared.Module);
        var hintName = module.Select(static (module, _) => module?.HintName);

        var handRegistrations = syntax
            .Find(HandRegistrationScan.IsCandidate, HandRegistrationScan.Parse)
            .SelectMany(static (registrations, _) => registrations)
            .CollectEquatable()
            .Select(static (registrations, _) => registrations.Distinct().ToEquatableArray())
            .WithTrackingName(TrackingNames.HandRegistrations);

        var sectionContext = new ModuleSectionContext(
            context,
            syntax,
            assemblyName,
            module,
            roleClasses,
            handRegistrations
        );
        var project = roleClasses
            .Select(static (roleClass, _) => roleClass.UnresolvedDependency)
            .WhereNotNull()
            .CollectEquatable()
            .Join(module)
            .Join(assemblyName)
            .Select(
                static (source, _) =>
                    ProjectModel.Start(
                        source.Right,
                        source.Left.Right,
                        source.Left.Right is null ? EquatableArray<DiagnosticInfo>.Empty : source.Left.Left
                    )
            );

        foreach (var section in _sections)
        {
            var name = section.Name;
            var output = section
                .Build(sectionContext)
                .Join(module)
                .Select(static (source, _) => source.Right is null ? source.Left.WithoutModule() : source.Left)
                .WithTrackingName(TrackingNames.Output(name));

            context.RegisterSourceOutput(
                output
                    .Select(static (output, _) => output.Source)
                    .WithTrackingName(TrackingNames.Source(name))
                    .Join(hintName),
                (productionContext, file) => _AddSource(productionContext, $"{file.Right}.{name}", file.Left)
            );

            project = project.Join(output).Select((source, _) => source.Left.With(name, source.Right));
        }

        var uses = syntax
            .Find(ProjectUseScan.IsCandidate, ProjectUseScan.Parse)
            .CollectEquatable()
            .Select(static (uses, _) => uses.Distinct().ToEquatableArray())
            .WithTrackingName(TrackingNames.ProjectUses);
        var unregistered = sectionContext
            .RolesOf<RequestHandler>()
            .Join(module)
            .Select(static (source, _) => source.Right is null ? source.Left : EquatableArray<RequestHandler>.Empty);

        project = project
            .Join(uses)
            .Join(unregistered)
            .Select(static (source, _) => source.Left.Left.With(source.Left.Right, source.Right));

        context.RegisterSourceOutput(
            project
                .Select(static (project, _) => project.Sections)
                .Join(declared)
                .Select(
                    static (source, _) =>
                        source.Right.Module is { } module
                            ? ModuleSource.WriteModule(module, source.Left, source.Right.Extras)
                            : null
                )
                .WithTrackingName(TrackingNames.Module)
                .Join(hintName),
            static (productionContext, file) => _AddSource(productionContext, file.Right, file.Left)
        );

        context.RegisterSourceOutput(
            project
                .Select(
                    static (project, _) =>
                        project.HasRegistrations || project.Facts.Count > 0
                            ? ModuleSource.WriteFacts(project.ModuleTypeName, project.Facts)
                            : null
                )
                .WithTrackingName(TrackingNames.Facts)
                .Join(hintName),
            static (productionContext, file) =>
                _AddSource(productionContext, file.Right is null ? "ModuleFacts" : $"{file.Right}.Facts", file.Left)
        );

        context.RegisterDiagnosticsOutput(
            project.Select(static (project, _) => project.Diagnostics).WithTrackingName(TrackingNames.Diagnostics)
        );

        context.RegisterDiagnosticsOutput(declared.Select(static (declared, _) => declared.Diagnostics));

        HostStep.Register(context, project.Select(static (project, _) => project.ToHostProject()));
    }

    private static void _AddSource(SourceProductionContext context, string? name, string? source)
    {
        if (source is not null)
        {
            context.AddSource(name + ".g.cs", SourceText.From(source, Encoding.UTF8));
        }
    }

    /// <summary>What every section together adds to one project.</summary>
    private sealed record ProjectModel(
        string AssemblyName,
        ModuleTarget? Module,
        EquatableArray<string> Sections,
        EquatableArray<ModuleFact> Facts,
        EquatableArray<DiagnosticInfo> Diagnostics
    )
    {
        /// <summary>
        /// Whether the module registers something. An empty one is not stated, so no host is asked to add it.
        /// </summary>
        public bool HasRegistrations => Module is not null && Sections.Count > 0;

        /// <summary>The module that the facts name, or <see langword="null"/>.</summary>
        public string? ModuleTypeName => HasRegistrations ? Module!.TypeName : null;

        /// <summary>
        /// The packages without which the module has no effect, or <see langword="null"/> when a section always has one.
        /// </summary>
        private EquatableArray<string>? UsedBy { get; init; } = EquatableArray<string>.Empty;

        public static ProjectModel Start(
            string assemblyName,
            ModuleTarget? module,
            IEnumerable<DiagnosticInfo> diagnostics
        ) =>
            new(
                assemblyName,
                module,
                EquatableArray<string>.Empty,
                EquatableArray<ModuleFact>.Empty,
                diagnostics.ToEquatableArray()
            );

        public ProjectModel With(string section, SectionOutput output) =>
            this with
            {
                Sections = output.Source is null ? Sections : Sections.Append(section).ToEquatableArray(),
                UsedBy =
                    output.Source is null ? UsedBy
                    : UsedBy is { } usedBy && output.UsedBy.Count > 0 ? usedBy.Union(output.UsedBy).ToEquatableArray()
                    : null,
                Facts = output.Facts.Count == 0 ? Facts : Facts.Concat(output.Facts).ToEquatableArray(),
                Diagnostics =
                    output.Diagnostics.Count == 0 && output.AlwaysDiagnostics.Count == 0
                        ? Diagnostics
                        : Diagnostics.Concat(output.Diagnostics).Concat(output.AlwaysDiagnostics).ToEquatableArray(),
            };

        public ProjectModel With(EquatableArray<ProjectUse> uses, EquatableArray<RequestHandler> unregistered)
        {
            var facts = ProjectUses.ToFacts(uses, Facts, unregistered).AsEnumerable();

            if (ModuleTypeName is { } module && UsedBy is { } usedBy)
            {
                facts = facts.Concat(
                    usedBy.Select(assembly => new ModuleFact(HostFactKinds.ModuleUsedBy, module, assembly))
                );
            }

            return this with
            {
                Facts = Facts.Concat(facts).ToEquatableArray(),
            };
        }

        public HostProject ToHostProject() =>
            new(
                AssemblyName,
                ModuleTypeName is { } module ? HostType.OfOwn(module) : null,
                Facts.Select(HostFact.OfOwn).ToEquatableArray()
            );
    }
}
