// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;

namespace Headless.Generators;

/// <summary>Checks whether generated code in the consuming assembly can reference a given type.</summary>
internal static class GeneratedCodeAccessibility
{
    /// <summary>
    /// Determines whether the specified type, its containing types, and its generic type arguments
    /// are accessible to generated code in <paramref name="compilation"/> and not file-local.
    /// </summary>
    public static bool IsAccessible(Compilation compilation, ITypeSymbol type)
    {
        switch (type)
        {
            case IDynamicTypeSymbol:
                return true;
            case IArrayTypeSymbol array:
                return IsAccessible(compilation, array.ElementType);
            case INamedTypeSymbol named:
                for (INamedTypeSymbol? current = named; current is not null; current = current.ContainingType)
                {
                    if (
                        current.IsFileLocal
                        || current.DeclaredAccessibility
                            is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal)
                        || !compilation.IsSymbolAccessibleWithin(current, compilation.Assembly)
                    )
                    {
                        return false;
                    }

                    if (current.TypeArguments.Any(argument => !IsAccessible(compilation, argument)))
                    {
                        return false;
                    }
                }

                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Determines whether the specified type and its containing types are accessible to generated code and not file-local,
    /// whatever their type arguments are. It answers for a generic definition, which has none.
    /// </summary>
    public static bool IsDeclarationAccessible(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.ContainingType)
        {
            if (
                current.IsFileLocal
                || current.DeclaredAccessibility
                    is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal)
            )
            {
                return false;
            }
        }

        return true;
    }
}
