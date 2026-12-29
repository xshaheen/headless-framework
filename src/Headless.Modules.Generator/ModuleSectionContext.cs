// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Headless.Modules.Generator.Registrations;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.Generator;

/// <summary>The providers the sections share.</summary>
internal sealed class ModuleSectionContext(
    IncrementalGeneratorInitializationContext generator,
    SyntaxScan syntax,
    IncrementalValueProvider<string> assemblyName,
    IncrementalValueProvider<ModuleTarget?> module,
    IncrementalValuesProvider<RoleClass> roleClasses,
    IncrementalValueProvider<EquatableArray<HandRegistration>> handRegistrations
)
{
    /// <summary>The generator's own context, for a section that finds declarations by an attribute.</summary>
    public IncrementalGeneratorInitializationContext Generator { get; } = generator;

    /// <summary>The walk over the project's syntax, for a section that finds declarations by their shape.</summary>
    public SyntaxScan Syntax { get; } = syntax;

    public IncrementalValueProvider<string> AssemblyName { get; } = assemblyName;

    /// <summary>
    /// The class that gets the registrations. A section writes no source without one, and the generator then drops
    /// everything else the section adds.
    /// </summary>
    public IncrementalValueProvider<ModuleTarget?> Module { get; } = module;

    /// <summary>The classes of the project that are registered by hand, in no fixed order.</summary>
    public IncrementalValueProvider<EquatableArray<HandRegistration>> HandRegistrations { get; } = handRegistrations;

    /// <summary>
    /// The models this section's <see cref="ModuleSection.Roles"/> read, in no fixed order. The value changes only when one
    /// of these models does, whatever the other sections find.
    /// </summary>
    public IncrementalValueProvider<EquatableArray<TModel>> RolesOf<TModel>()
        where TModel : RoleModel, IEquatable<TModel> =>
        roleClasses.SelectMany(static (roleClass, _) => roleClass.Roles.OfType<TModel>()).CollectEquatable();
}
