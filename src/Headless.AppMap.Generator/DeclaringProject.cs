// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection.Metadata;

namespace Headless.AppMap.Generator;

/// <summary>One assembly that states facts.</summary>
/// <param name="Name">The assembly name.</param>
/// <param name="Module">The generated module, or <see langword="null"/> when the project has none.</param>
/// <param name="Facts">What the project declares, in the order of the assembly.</param>
internal sealed record DeclaringProject(string Name, TypeName? Module, IReadOnlyList<DeclaredFact> Facts)
{
    /// <summary>The format of the facts when this tool cannot read it, or <see langword="null"/>. Then there are no facts.</summary>
    public string? UnreadableFormat { get; init; }

    /// <summary>Whether the project adds the module of another project.</summary>
    public bool AddsOtherModule => AddedModules.Any(module => !_IsOwn(module));

    /// <summary>Whether the project adds a module.</summary>
    public bool AddsModule => AddedModules.Any();

    private IEnumerable<TypeName> AddedModules =>
        Facts.Where(fact => fact.Kind is FactReader.ModuleAdded).Select(fact => fact.Subject);

    // A type of the assembly itself has no assembly in its name.
    private bool _IsOwn(TypeName module) =>
        module.AssemblyName is null && string.Equals(module.FullName, Module?.FullName, StringComparison.Ordinal);
}
