// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives.Generator.Helpers;
using Headless.Primitives.Generator.Models;
using Microsoft.CodeAnalysis;

namespace Headless.Primitives.Generator.Extensions;

/// <summary>Extension methods for working with Roslyn's Compilation and related types.</summary>
internal static class CompilationExtensions
{
    /// <summary>Checks if the given named type symbol implements the IPrimitive interface.</summary>
    /// <param name="x">The named type symbol to check.</param>
    /// <returns>True if the type implements the IPrimitive interface; otherwise, false.</returns>
    public static bool IsImplementIPrimitive(this INamedTypeSymbol x)
    {
        return x.IsGenericType
            && string.Equals(x.Name, AbstractionConstants.Interface, StringComparison.Ordinal)
            && x.IsInPrimitivesGeneratorNamespace();
    }

    /// <summary>Checks if a top-level symbol is declared in the <c>Headless.Primitives.Generator</c> namespace.</summary>
    public static bool IsInPrimitivesGeneratorNamespace(this INamedTypeSymbol? symbol)
    {
        // Compare namespace parts directly (cheap) instead of ToDisplayString (expensive)
        return symbol
            is {
                ContainingType: null,
                ContainingNamespace:
                {
                    Name: AbstractionConstants.NamespacePart3,
                    ContainingNamespace:
                    {
                        Name: AbstractionConstants.NamespacePart2,
                        ContainingNamespace:
                        { Name: AbstractionConstants.NamespacePart1, ContainingNamespace.IsGlobalNamespace: true },
                    },
                },
            };
    }

    /// <summary>
    /// Gets the underlying primitive type information associated with the specified named type symbol.
    /// </summary>
    /// <param name="type">The named type symbol for which to retrieve the underlying primitive type information.</param>
    /// <param name="domainTypes">A list of named type symbols representing domain types to track recursion.</param>
    /// <returns>A tuple containing the <see cref="PrimitiveUnderlyingType"/> enum value representing the primitive type and the corresponding named type symbol.</returns>
    public static (PrimitiveUnderlyingType underlyingType, INamedTypeSymbol typeSymbol) GetUnderlyingPrimitiveType(
        this INamedTypeSymbol type,
        List<INamedTypeSymbol> domainTypes
    )
    {
        var visited = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);

        while (true)
        {
            var underlyingType = type.GetPrimitiveUnderlyingType();

            if (underlyingType != PrimitiveUnderlyingType.Other)
            {
                return (underlyingType, type);
            }

            if (!visited.Add(type))
            {
                return (PrimitiveUnderlyingType.Other, type);
            }

            var domainType = type.AllInterfaces.FirstOrDefault(x => x.IsImplementIPrimitive());

            if (domainType is null)
            {
                return (PrimitiveUnderlyingType.Other, type);
            }

            // Recurse into the domain type; a non-named type argument (such as an array) is unsupported, not fatal.
            if (domainType.TypeArguments[0] is not INamedTypeSymbol primitiveType)
            {
                return (PrimitiveUnderlyingType.Other, type);
            }

            domainTypes.Add(type);
            type = primitiveType;
        }
    }

    public static string? GetStringSyntaxAttribute(this INamedTypeSymbol primitiveType)
    {
        var underlyingType = primitiveType.GetPrimitiveUnderlyingType();

        return underlyingType.GetStringSyntaxAttribute();
    }

    /// <summary>Gets the StringSyntax attribute for a given PrimitiveUnderlyingType.</summary>
    /// <param name="underlyingType">The underlying type enum.</param>
    /// <returns>The StringSyntax attribute string or null.</returns>
    public static string? GetStringSyntaxAttribute(this PrimitiveUnderlyingType underlyingType)
    {
        return underlyingType switch
        {
            PrimitiveUnderlyingType.String =>
                "[global::System.Diagnostics.CodeAnalysis.StringSyntax(global::System.Diagnostics.CodeAnalysis.StringSyntaxAttribute.CompositeFormat)]",
            PrimitiveUnderlyingType.Guid =>
                "[global::System.Diagnostics.CodeAnalysis.StringSyntax(global::System.Diagnostics.CodeAnalysis.StringSyntaxAttribute.GuidFormat)]",
            PrimitiveUnderlyingType.TimeSpan =>
                "[global::System.Diagnostics.CodeAnalysis.StringSyntax(global::System.Diagnostics.CodeAnalysis.StringSyntaxAttribute.TimeSpanFormat)]",
            PrimitiveUnderlyingType.TimeOnly =>
                "[global::System.Diagnostics.CodeAnalysis.StringSyntax(global::System.Diagnostics.CodeAnalysis.StringSyntaxAttribute.TimeOnlyFormat)]",
            PrimitiveUnderlyingType.DateOnly =>
                "[global::System.Diagnostics.CodeAnalysis.StringSyntax(global::System.Diagnostics.CodeAnalysis.StringSyntaxAttribute.DateOnlyFormat)]",
            PrimitiveUnderlyingType.DateTime =>
                "[global::System.Diagnostics.CodeAnalysis.StringSyntax(global::System.Diagnostics.CodeAnalysis.StringSyntaxAttribute.DateTimeFormat)]",
            PrimitiveUnderlyingType.DateTimeOffset =>
                "[global::System.Diagnostics.CodeAnalysis.StringSyntax(global::System.Diagnostics.CodeAnalysis.StringSyntaxAttribute.DateTimeFormat)]",
            PrimitiveUnderlyingType.Byte
            or PrimitiveUnderlyingType.SByte
            or PrimitiveUnderlyingType.Int16
            or PrimitiveUnderlyingType.UInt16
            or PrimitiveUnderlyingType.Int32
            or PrimitiveUnderlyingType.UInt32
            or PrimitiveUnderlyingType.Int64
            or PrimitiveUnderlyingType.UInt64
            or PrimitiveUnderlyingType.Decimal
            or PrimitiveUnderlyingType.Single
            or PrimitiveUnderlyingType.Double =>
                "[global::System.Diagnostics.CodeAnalysis.StringSyntax(global::System.Diagnostics.CodeAnalysis.StringSyntaxAttribute.NumericFormat)]",

            _ => null,
        };
    }
}
