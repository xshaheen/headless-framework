// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;

namespace Headless.Analyzers;

/// <summary>Finds the codes of a generated error catalog, also in a compiled reference.</summary>
internal static class ErrorCatalogCodes
{
    private const string _CatalogGenerator = "Headless.Resources.Generator";

    /// <summary>
    /// The class that declares the codes of <paramref name="section"/>: <c>Catalog.Codes</c>, or
    /// <c>Catalog.Codes.Section</c>. Every entry has a code there under its own name. A method added by hand to the
    /// partial class has none, and it can return a set that names its fields.
    /// </summary>
    public static INamedTypeSymbol? Find(INamedTypeSymbol? section)
    {
        if (section is null)
        {
            return null;
        }

        // The generator marks the outermost class of a catalog.
        foreach (var attribute in section.GetAttributes())
        {
            if (
                attribute is { AttributeClass.Name: "GeneratedCodeAttribute", ConstructorArguments.Length: > 0 }
                && attribute.ConstructorArguments[0].Value is _CatalogGenerator
            )
            {
                return _FindNested(section, "Codes");
            }
        }

        return Find(section.ContainingType) is { } parent ? _FindNested(parent, section.Name) : null;
    }

    private static INamedTypeSymbol? _FindNested(INamedTypeSymbol type, string name)
    {
        var nested = type.GetTypeMembers(name);

        return nested.IsEmpty ? null : nested[0];
    }
}
