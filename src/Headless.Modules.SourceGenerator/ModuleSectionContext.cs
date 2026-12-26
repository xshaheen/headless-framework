// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator;

/// <summary>The providers the sections share.</summary>
internal sealed class ModuleSectionContext(
    IncrementalGeneratorInitializationContext generator,
    IncrementalValueProvider<string> assemblyName,
    IncrementalValuesProvider<RoleClass> roleClasses
)
{
    /// <summary>The generator's own context, for a section that finds declarations by an attribute.</summary>
    public IncrementalGeneratorInitializationContext Generator { get; } = generator;

    public IncrementalValueProvider<string> AssemblyName { get; } = assemblyName;

    /// <summary>
    /// The models this section's <see cref="ModuleSection.Roles"/> read, in no fixed order. The value changes only when one
    /// of these models does, whatever the other sections find.
    /// </summary>
    public IncrementalValueProvider<EquatableArray<TModel>> RolesOf<TModel>()
        where TModel : RoleModel, IEquatable<TModel> =>
        roleClasses
            .SelectMany(static (roleClass, _) => roleClass.Roles.OfType<TModel>())
            .Collect()
            .Select(static (roles, _) => roles.ToEquatableArray());
}
