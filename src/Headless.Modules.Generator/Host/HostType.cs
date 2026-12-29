// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;

namespace Headless.Modules.Generator.Host;

/// <summary>A type that a fact names, as the host's build keeps it.</summary>
/// <param name="Name">The full name, as C# writes it after <c>global::</c>.</param>
/// <param name="Assembly">
/// The assembly of the part of the type that the host cannot name, or <see langword="null"/> when it can name all of it.
/// Two projects may each have a type of one name, and these are two types.
/// </param>
internal sealed record HostType(string Name, string? Assembly)
{
    /// <summary>A type as the project that is being built names it.</summary>
    public static HostType OfOwn(string typeName) => new(TypeNameText.Display(typeName), Assembly: null);

    /// <summary>
    /// The part of <paramref name="type"/> that the source of <paramref name="compilation"/> cannot name after
    /// <c>global::</c>, or <see langword="null"/>.
    /// </summary>
    public static ITypeSymbol? UnreachablePartOf(ITypeSymbol type, Compilation compilation) =>
        PartsOf(type).FirstOrDefault(part => !_IsReachable(part, compilation));

    /// <summary>Every type that C# names when it writes <paramref name="type"/>, from the outside to the inside.</summary>
    public static IEnumerable<ITypeSymbol> PartsOf(ITypeSymbol type)
    {
        while (type is IArrayTypeSymbol array)
        {
            type = array.ElementType;
        }

        yield return type;

        // typeof(List<>) has type arguments that are no types.
        for (
            var current = type as INamedTypeSymbol;
            current is { IsUnboundGenericType: false };
            current = current.ContainingType
        )
        {
            foreach (var argument in current.TypeArguments)
            {
                foreach (var part in PartsOf(argument))
                {
                    yield return part;
                }
            }
        }
    }

    private static bool _IsReachable(ITypeSymbol part, Compilation compilation) =>
        part is IDynamicTypeSymbol
        || (
            part is INamedTypeSymbol named and not IErrorTypeSymbol
            && compilation.IsSymbolAccessibleWithin(named.OriginalDefinition, compilation.Assembly)
            && !_HasOnlyAliases(named.ContainingAssembly, compilation)
        );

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
