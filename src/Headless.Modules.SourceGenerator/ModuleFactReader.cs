// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator;

/// <summary>Reads the facts that <see cref="ModuleSource.WriteFacts"/> wrote into a referenced assembly.</summary>
internal static class ModuleFactReader
{
    /// <summary>What every fact of <paramref name="kind"/> is about, its <c>Related</c> type.</summary>
    public static IEnumerable<INamedTypeSymbol> RelatedTypesOf(IAssemblySymbol assembly, string kind) =>
        _FactsOf(assembly, kind).Select(fact => fact.Related).OfType<INamedTypeSymbol>();

    /// <summary>The durable name every fact of <paramref name="kind"/> states, its <c>Identity</c>.</summary>
    public static IEnumerable<string> IdentitiesOf(IAssemblySymbol assembly, string kind) =>
        _FactsOf(assembly, kind).Select(fact => fact.Identity).OfType<string>();

    /// <summary>Whether <paramref name="attribute"/> heads the facts of an assembly.</summary>
    public static bool IsManifest(AttributeData attribute) => _Is(attribute, "ModuleManifestAttribute");

    /// <summary>The format of the facts, or <see langword="null"/> when the manifest has another shape.</summary>
    public static int? FormatOf(AttributeData manifest) =>
        manifest.ConstructorArguments.Length == 1 ? manifest.ConstructorArguments[0].Value as int? : null;

    /// <summary>
    /// The facts that <paramref name="attribute"/> states, and none when it is no fact or has a shape this build does not
    /// know. Anything but the kind and the subject may be missing.
    /// </summary>
    public static IEnumerable<ReferencedFact> FactsOf(AttributeData attribute) =>
        _Is(attribute, "ModuleFactAttribute") ? _Single(attribute)
        : _Is(attribute, "ModuleFactsAttribute") ? _Subjects(attribute)
        : _Is(attribute, "ModuleFactPairsAttribute") ? _Pairs(attribute)
        : [];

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

    private static IEnumerable<ReferencedFact> _Single(AttributeData attribute) =>
        attribute.ConstructorArguments is { Length: 2 } arguments
        && arguments[0] is { Kind: not TypedConstantKind.Array, Value: string kind }
        && arguments[1] is { Kind: not TypedConstantKind.Array, Value: ITypeSymbol subject }
            ? [new ReferencedFact(kind, subject, attribute)]
            : [];

    private static IEnumerable<ReferencedFact> _Subjects(AttributeData attribute) =>
        _TypesOf(attribute, out var kind).OfType<ITypeSymbol>().Select(subject => new ReferencedFact(kind, subject));

    private static IEnumerable<ReferencedFact> _Pairs(AttributeData attribute)
    {
        var types = _TypesOf(attribute, out var kind);

        for (var index = 0; index + 1 < types.Length; index += 2)
        {
            if (types[index] is { } subject)
            {
                yield return new ReferencedFact(kind, subject) { Related = types[index + 1] };
            }
        }
    }

    private static ITypeSymbol?[] _TypesOf(AttributeData attribute, out string kind)
    {
        if (
            attribute.ConstructorArguments is { Length: 2 } arguments
            && arguments[0] is { Kind: not TypedConstantKind.Array, Value: string stated }
            && arguments[1] is { Kind: TypedConstantKind.Array, IsNull: false } types
        )
        {
            kind = stated;
            return [.. types.Values.Select(type => type.Value as ITypeSymbol)];
        }

        kind = "";
        return [];
    }

    // An assembly with no manifest, or with a fact format this build does not know, states none.
    private static IEnumerable<ReferencedFact> _FactsOf(IAssemblySymbol assembly, string kind)
    {
        var attributes = assembly.GetAttributes();

        if (!attributes.Any(attribute => IsManifest(attribute) && FormatOf(attribute) is ModuleSource.FactFormat))
        {
            yield break;
        }

        foreach (var fact in attributes.SelectMany(FactsOf))
        {
            if (string.Equals(fact.Kind, kind, StringComparison.Ordinal))
            {
                yield return fact;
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
