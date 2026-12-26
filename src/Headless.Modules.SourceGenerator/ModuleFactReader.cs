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

    /// <summary>Whether <paramref name="attribute"/> heads the facts of an assembly.</summary>
    public static bool IsManifest(AttributeData attribute) => _Is(attribute, "ModuleManifestAttribute");

    /// <summary>The format of the facts, or <see langword="null"/> when the manifest has another shape.</summary>
    public static int? FormatOf(AttributeData manifest) =>
        manifest.ConstructorArguments.Length == 1 ? manifest.ConstructorArguments[0].Value as int? : null;

    /// <summary>What a fact is and its subject, or <see langword="null"/>. Anything else about it may be missing.</summary>
    public static (string Kind, ITypeSymbol Subject)? FactOf(AttributeData attribute) =>
        _Is(attribute, "ModuleFactAttribute")
        && attribute.ConstructorArguments.Length == 2
        && attribute.ConstructorArguments[0].Value is string kind
        && attribute.ConstructorArguments[1].Value is ITypeSymbol subject
            ? (kind, subject)
            : null;

    /// <summary>The value of a named argument, or <see langword="null"/>.</summary>
    public static T? ValueOf<T>(AttributeData attribute, string property)
        where T : class
    {
        foreach (var argument in attribute.NamedArguments)
        {
            if (string.Equals(argument.Key, property, StringComparison.Ordinal))
            {
                return argument.Value.Value as T;
            }
        }

        return null;
    }

    private static IEnumerable<T> _ValuesOf<T>(IAssemblySymbol assembly, string kind, string property)
        where T : class => _FactsOf(assembly, kind).Select(fact => ValueOf<T>(fact.Fact, property)).OfType<T>();

    // An assembly with no manifest, or with a fact format this build does not know, states none.
    private static IEnumerable<(AttributeData Fact, ITypeSymbol Subject)> _FactsOf(
        IAssemblySymbol assembly,
        string kind
    )
    {
        var attributes = assembly.GetAttributes();

        if (!attributes.Any(attribute => IsManifest(attribute) && FormatOf(attribute) is ModuleSource.FactFormat))
        {
            yield break;
        }

        foreach (var attribute in attributes)
        {
            if (FactOf(attribute) is var (found, subject) && string.Equals(found, kind, StringComparison.Ordinal))
            {
                yield return (attribute, subject);
            }
        }
    }

    // The simple-name check runs first: it rejects nearly every assembly attribute without formatting the name of its
    // class, and a section may run this over every reference on each edit.
    private static bool _Is(AttributeData attribute, string name) =>
        string.Equals(attribute.AttributeClass?.Name, name, StringComparison.Ordinal)
        && attribute.AttributeClass!.ContainingNamespace
            is {
                Name: "Hosting",
                ContainingNamespace: { Name: "Headless", ContainingNamespace.IsGlobalNamespace: true }
            };
}
