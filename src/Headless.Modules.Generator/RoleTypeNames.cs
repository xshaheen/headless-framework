// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Generators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.Generator;

/// <summary>Names the types of a handler, for the generated code and for the rules.</summary>
internal static class RoleTypeNames
{
    // A tuple's element names are no part of its type, so two types that differ only in them are the same type.
    private static readonly SymbolDisplayFormat _Format =
        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.ExpandValueTuple
        );

    /// <summary>
    /// The fully qualified name of <paramref name="type"/>. A generic definition keeps its type parameters, and
    /// <see langword="dynamic"/> is written as <see langword="object"/> so generated <see langword="typeof"/>
    /// expressions compile and match the CLR type.
    /// </summary>
    public static string Of(ITypeSymbol type)
    {
        if (!_HasDynamic(type))
        {
            return type.ToDisplayString(_Format);
        }

        var text = new StringBuilder();
        foreach (var part in type.ToDisplayParts(_Format))
        {
            text.Append(part.Symbol is IDynamicTypeSymbol ? "object" : part.ToString());
        }

        return text.ToString();
    }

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
    public static ITypeSymbol InaccessiblePartOf(Compilation compilation, ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol array)
        {
            return InaccessiblePartOf(compilation, array.ElementType);
        }

        for (var current = type as INamedTypeSymbol; current is not null; current = current.ContainingType)
        {
            var argument = current.TypeArguments.FirstOrDefault(argument =>
                !GeneratedCodeAccessibility.IsAccessible(compilation, argument)
            );

            if (argument is not null)
            {
                return InaccessiblePartOf(compilation, argument);
            }
        }

        return type;
    }

    private static bool _HasDynamic(ITypeSymbol type) =>
        type switch
        {
            IDynamicTypeSymbol => true,
            IArrayTypeSymbol array => _HasDynamic(array.ElementType),
            INamedTypeSymbol named => named.TypeArguments.Any(_HasDynamic)
                || (named.ContainingType is { } container && _HasDynamic(container)),
            _ => false,
        };
}
