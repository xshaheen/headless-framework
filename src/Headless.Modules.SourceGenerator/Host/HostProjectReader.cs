// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>
/// Reads the facts of every reference of the host and reduces them at once to values, so that no symbol stays in the
/// pipeline.
/// </summary>
/// <remarks>
/// A kind of fact and a property that no check knows are skipped, so a newer package can add either one without a new
/// format.
/// </remarks>
internal static class HostProjectReader
{
    private const string _AttributeAssembly = "Headless.Checks";

    /// <param name="compilation">The host.</param>
    /// <param name="kinds">The kinds of fact that some check reads.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public static EquatableArray<HostProject> Read(
        Compilation compilation,
        ImmutableHashSet<string> kinds,
        CancellationToken cancellationToken
    )
    {
        var types = new HostTypeNames(compilation);
        var projects = _Read(compilation, types, kinds, cancellationToken);

        return types.HasShared ? _Read(compilation, types, kinds, cancellationToken) : projects;
    }

    private static EquatableArray<HostProject> _Read(
        Compilation compilation,
        HostTypeNames types,
        ImmutableHashSet<string> kinds,
        CancellationToken cancellationToken
    )
    {
        var projects = new List<HostProject>();
        var names = new HashSet<string>(StringComparer.Ordinal);

        // Each assembly comes once, on however many paths the host reaches it.
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_CanStateFacts(assembly) && _Read(assembly, types, kinds) is { } project && names.Add(project.Name))
            {
                projects.Add(project);
            }
        }

        return projects.OrderBy(project => project.Name, StringComparer.Ordinal).ToEquatableArray();
    }

    // The attributes of a fact come from one assembly, so nearly every reference is left out before its attributes load.
    private static bool _CanStateFacts(IAssemblySymbol assembly) =>
        assembly.Modules.Any(module =>
            module.ReferencedAssemblies.Any(reference =>
                string.Equals(reference.Name, _AttributeAssembly, StringComparison.Ordinal)
            )
        );

    private static HostProject? _Read(IAssemblySymbol assembly, HostTypeNames types, ImmutableHashSet<string> kinds)
    {
        var attributes = assembly.GetAttributes();

        if (attributes.FirstOrDefault(ModuleFactReader.IsManifest) is not { } manifest)
        {
            return null;
        }

        var format = ModuleFactReader.FormatOf(manifest);

        if (format is not ModuleSource.FactFormat)
        {
            return HostProject.Unreadable(assembly.Name, format);
        }

        return new HostProject(
            assembly.Name,
            ModuleFactReader.ValueOf<ITypeSymbol>(manifest, "Module") is { } module ? types.Of(module) : null,
            attributes
                .Select(attribute =>
                    ModuleFactReader.FactOf(attribute) is var (kind, subject) && kinds.Contains(kind)
                        ? _Reduce(kind, subject, attribute, types)
                        : null
                )
                .OfType<HostFact>()
                .ToEquatableArray()
        );
    }

    private static HostFact _Reduce(string kind, ITypeSymbol subject, AttributeData fact, HostTypeNames types)
    {
        var related = ModuleFactReader.ValueOf<ITypeSymbol>(fact, "Related");

        return new HostFact(
            kind,
            types.Of(subject),
            ModuleFactReader.ValueOf<string>(fact, "Identity"),
            related is null ? null : types.Of(related),
            related is INamedTypeSymbol { IsUnboundGenericType: false, TypeArguments.Length: > 0 } closed
                ? types.Of(closed.TypeArguments[0])
                : null,
            ModuleFactReader.ValueOf<string>(fact, "Member"),
            ModuleFactReader.ValueOf<object>(fact, "ConsumedElsewhere") is true
        );
    }
}
