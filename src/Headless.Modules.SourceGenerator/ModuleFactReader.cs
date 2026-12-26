// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator;

/// <summary>Reads the facts that <see cref="ModuleSource.WriteFacts"/> wrote into a referenced assembly.</summary>
internal static class ModuleFactReader
{
    /// <summary>What every fact of <paramref name="kind"/> is about, its <c>Related</c> type.</summary>
    public static IEnumerable<INamedTypeSymbol> RelatedTypesOf(IAssemblySymbol assembly, string kind) =>
        _ValuesOf<INamedTypeSymbol>(assembly, kind, "Related");

    /// <summary>The durable name every fact of <paramref name="kind"/> states, its <c>Identity</c>.</summary>
    public static IEnumerable<string> IdentitiesOf(IAssemblySymbol assembly, string kind) =>
        _ValuesOf<string>(assembly, kind, "Identity");

    // An assembly with no manifest, or with a fact format this build does not know, states none.
    private static IEnumerable<T> _ValuesOf<T>(IAssemblySymbol assembly, string kind, string property)
    {
        var attributes = assembly.GetAttributes();

        if (!attributes.Any(_IsReadableManifest))
        {
            return [];
        }

        return attributes
            .Where(attribute =>
                _Is(attribute, "ModuleFactAttribute")
                && attribute.ConstructorArguments.Length == 2
                && string.Equals(attribute.ConstructorArguments[0].Value as string, kind, StringComparison.Ordinal)
            )
            .SelectMany(attribute => attribute.NamedArguments)
            .Where(argument => string.Equals(argument.Key, property, StringComparison.Ordinal))
            .Select(argument => argument.Value.Value)
            .OfType<T>();
    }

    private static bool _IsReadableManifest(AttributeData attribute) =>
        _Is(attribute, "ModuleManifestAttribute")
        && attribute.ConstructorArguments.Length == 1
        && attribute.ConstructorArguments[0].Value is ModuleSource.FactFormat;

    // The simple-name check runs first: it rejects nearly every assembly attribute without formatting the name of its
    // class, and a section may run this over every reference on each edit.
    private static bool _Is(AttributeData attribute, string name) =>
        string.Equals(attribute.AttributeClass?.Name, name, StringComparison.Ordinal)
        && string.Equals(
            attribute.AttributeClass!.ContainingNamespace.ToDisplayString(),
            "Headless.Hosting",
            StringComparison.Ordinal
        );
}
