// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.SourceGenerator.Jobs;
using Headless.Modules.SourceGenerator.Registrations;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator;

/// <summary>The providers the sections share.</summary>
internal sealed class ModuleSectionContext(
    IncrementalGeneratorInitializationContext generator,
    SyntaxScan syntax,
    IncrementalValueProvider<string> assemblyName,
    IncrementalValuesProvider<RoleClass> roleClasses,
    IncrementalValueProvider<EquatableArray<HandRegistration>> handRegistrations
)
{
    /// <summary>The generator's own context, for a section that finds declarations by an attribute.</summary>
    public IncrementalGeneratorInitializationContext Generator { get; } = generator;

    /// <summary>The walk over the project's syntax, for a section that finds declarations by their shape.</summary>
    public SyntaxScan Syntax { get; } = syntax;

    public IncrementalValueProvider<string> AssemblyName { get; } = assemblyName;

    /// <summary>The classes of the project that are registered by hand, in no fixed order.</summary>
    public IncrementalValueProvider<EquatableArray<HandRegistration>> HandRegistrations { get; } = handRegistrations;

    /// <summary>The middleware attributes of jobs, once a section asked for them. Read them with <see cref="JobSection.MiddlewareOf"/>.</summary>
    internal IncrementalValueProvider<EquatableArray<MiddlewareResult>>? Middleware { get; set; }

    /// <summary>
    /// The models this section's <see cref="ModuleSection.Roles"/> read, in no fixed order. The value changes only when one
    /// of these models does, whatever the other sections find.
    /// </summary>
    public IncrementalValueProvider<EquatableArray<TModel>> RolesOf<TModel>()
        where TModel : RoleModel, IEquatable<TModel> =>
        roleClasses.SelectMany(static (roleClass, _) => roleClass.Roles.OfType<TModel>()).CollectEquatable();
}
