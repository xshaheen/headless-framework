// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>A type that a fact names, as the host's build keeps it.</summary>
/// <param name="Name">The full name, as C# writes it after <c>global::</c>.</param>
/// <param name="Assembly">
/// The assembly of the part of the type that the host cannot name, or <see langword="null"/> when it can name all of it.
/// Two projects may each have an internal type of one name, and these are two types.
/// </param>
internal sealed record HostType(string Name, string? Assembly)
{
    /// <summary>A type as the project that is being built names it.</summary>
    public static HostType OfOwn(string typeName) => new(TypeNameText.Display(typeName), Assembly: null);

    public static HostType Of(ITypeSymbol type, Compilation compilation) =>
        new(
            TypeNameText.Display(RoleTypeNames.Of(type)),
            UnreachablePartOf(type, compilation) is { } part ? part.ContainingAssembly?.Name ?? "" : null
        );

    /// <summary>
    /// The part of <paramref name="type"/> that the source of <paramref name="compilation"/> cannot name after
    /// <c>global::</c>, or <see langword="null"/>.
    /// </summary>
    public static ITypeSymbol? UnreachablePartOf(ITypeSymbol type, Compilation compilation)
    {
        if (type is IArrayTypeSymbol array)
        {
            return UnreachablePartOf(array.ElementType, compilation);
        }

        if (
            type is not INamedTypeSymbol named
            || named is IErrorTypeSymbol
            || !compilation.IsSymbolAccessibleWithin(named.OriginalDefinition, compilation.Assembly)
            || _HasOnlyAliases(named.ContainingAssembly, compilation)
        )
        {
            return type;
        }

        // typeof(List<>) has type arguments that are no types.
        for (var current = named; current is { IsUnboundGenericType: false }; current = current.ContainingType)
        {
            foreach (var argument in current.TypeArguments)
            {
                if (UnreachablePartOf(argument, compilation) is { } part)
                {
                    return part;
                }
            }
        }

        return null;
    }

    // A reference with an extern alias alone is out of reach of global::. Almost no project has one, so the assembly is
    // looked up only behind an alias.
    private static bool _HasOnlyAliases(IAssemblySymbol assembly, Compilation compilation)
    {
        foreach (var reference in compilation.ExternalReferences)
        {
            if (
                reference.Properties.Aliases is { IsDefaultOrEmpty: false } aliases
                && !aliases.Contains("global", StringComparer.Ordinal)
                && SymbolEqualityComparer.Default.Equals(compilation.GetAssemblyOrModuleSymbol(reference), assembly)
            )
            {
                return true;
            }
        }

        return false;
    }
}
