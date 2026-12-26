// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Registrations;

/// <summary>Names the classes of the project as a cached step keeps them.</summary>
internal static class ClassNames
{
    // The default format writes a keyword as @event, which is no part of the name.
    private static readonly SymbolDisplayFormat _Namespace = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces
    );

    /// <summary>
    /// The metadata name of <paramref name="type"/>, which finds the class again in a later compilation. Every
    /// construction of a generic class has the name of its definition.
    /// </summary>
    public static string MetadataNameOf(INamedTypeSymbol type)
    {
        if (type.ContainingType is { } containing)
        {
            return MetadataNameOf(containing) + "+" + type.MetadataName;
        }

        return type.ContainingNamespace is { IsGlobalNamespace: false } @namespace
            ? @namespace.ToDisplayString(_Namespace) + "." + type.MetadataName
            : type.MetadataName;
    }
}
