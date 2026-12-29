// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator;

/// <summary>Names the types of a handler, for the generated code and for the rules.</summary>
internal static class RoleTypeNames
{
    // A tuple's element names are no part of its type, so two types that differ only in them are the same type.
    private static readonly SymbolDisplayFormat _Format =
        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.ExpandValueTuple
        );

    /// <summary>The fully qualified name of <paramref name="type"/>. A generic definition keeps its type parameters.</summary>
    public static string Of(ITypeSymbol type) => type.ToDisplayString(_Format);

    /// <summary>The generic definitions of the generic base classes of <paramref name="type"/>.</summary>
    public static IEnumerable<string> GenericBasesOf(INamedTypeSymbol type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType)
            {
                yield return Of(current.OriginalDefinition);
            }
        }
    }

    /// <summary>The definitions of the base classes of <paramref name="type"/> that its own project declares.</summary>
    public static IEnumerable<string> OwnBasesOf(INamedTypeSymbol type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.ContainingAssembly, type.ContainingAssembly))
            {
                yield return Of(current.OriginalDefinition);
            }
        }
    }

    /// <summary>
    /// The type to change: for <c>List&lt;Hidden&gt;</c> and <c>Outer&lt;Hidden&gt;.Inner</c> that is Hidden, because
    /// changing the rest does not help.
    /// </summary>
    public static ITypeSymbol InaccessiblePartOf(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol array)
        {
            return InaccessiblePartOf(array.ElementType);
        }

        for (var current = type as INamedTypeSymbol; current is not null; current = current.ContainingType)
        {
            var argument = current.TypeArguments.FirstOrDefault(argument =>
                !GeneratedCodeAccessibility.IsAccessible(argument)
            );

            if (argument is not null)
            {
                return InaccessiblePartOf(argument);
            }
        }

        return type;
    }
}
