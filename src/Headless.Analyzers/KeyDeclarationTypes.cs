// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Headless.Analyzers;

/// <summary>
/// The types of one compilation that name something once for all its users: a definition, a topic, a cache entry, or a lock.
/// </summary>
internal sealed class KeyDeclarationTypes
{
    /// <summary>
    /// The definition keys. Each one takes its name as the first constructor argument, and has a <c>FromRuntimeName</c>
    /// factory on the type of the same name without type parameters.
    /// </summary>
    private static readonly string[] _DefinitionNames =
    [
        "Headless.Permissions.Permission",
        "Headless.Settings.Setting`1",
        "Headless.Features.Feature`1",
    ];

    /// <summary>The topics, which have the same shape as the definitions and allow fewer characters in the name.</summary>
    private static readonly string[] _TopicNames =
    [
        "Headless.Messaging.CommittedTopic`1",
        "Headless.Messaging.SignalTopic`1",
    ];

    /// <summary>
    /// The cache entries and locks. Each one takes its name as the first constructor argument. They have no factory for a
    /// run-time name, because the string members of the cache and the lock take a computed key.
    /// </summary>
    private static readonly string[] _KeylessNames =
    [
        "Headless.Caching.CacheEntry`1",
        "Headless.DistributedLocks.LockKey",
    ];

    private static readonly string[] _KeyedNames =
    [
        "Headless.Caching.CacheEntry`2",
        "Headless.DistributedLocks.LockKey`1",
    ];

    private readonly ImmutableArray<INamedTypeSymbol> _definitions;
    private readonly ImmutableArray<INamedTypeSymbol> _topics;
    private readonly ImmutableArray<INamedTypeSymbol> _keyless;
    private readonly ImmutableArray<INamedTypeSymbol> _keyed;
    private readonly INamedTypeSymbol? _spanFormattable;
    private readonly INamedTypeSymbol? _generatedId;

    private KeyDeclarationTypes(
        Compilation compilation,
        ImmutableArray<INamedTypeSymbol> definitions,
        ImmutableArray<INamedTypeSymbol> topics,
        ImmutableArray<INamedTypeSymbol> keyless,
        ImmutableArray<INamedTypeSymbol> keyed
    )
    {
        _definitions = definitions;
        _topics = topics;
        _keyless = keyless;
        _keyed = keyed;
        _spanFormattable = compilation.GetTypeByMetadataName("System.ISpanFormattable");
        _generatedId = compilation.GetTypeByMetadataName("Headless.Generator.Primitives.IPrimitive`1");
    }

    /// <summary>Resolves the types, or returns <see langword="null"/> when the compilation references none of them.</summary>
    public static KeyDeclarationTypes? Find(Compilation compilation)
    {
        var definitions = TypeLookup.Resolve(compilation, _DefinitionNames);
        var topics = TypeLookup.Resolve(compilation, _TopicNames);
        var keyless = TypeLookup.Resolve(compilation, _KeylessNames);
        var keyed = TypeLookup.Resolve(compilation, _KeyedNames);

        return definitions.IsEmpty && topics.IsEmpty && keyless.IsEmpty && keyed.IsEmpty
            ? null
            : new KeyDeclarationTypes(compilation, definitions, topics, keyless, keyed);
    }

    /// <summary>Whether <paramref name="type"/> is a permission, setting, or feature.</summary>
    public bool IsDefinition(INamedTypeSymbol type)
    {
        return TypeLookup.Contains(_definitions, type);
    }

    /// <summary>Whether <paramref name="type"/> is the topic of a message.</summary>
    public bool IsTopic(INamedTypeSymbol type)
    {
        return TypeLookup.Contains(_topics, type);
    }

    /// <summary>Whether <paramref name="type"/> is a cache entry or lock whose name is the whole key.</summary>
    public bool IsKeyless(INamedTypeSymbol type)
    {
        return TypeLookup.Contains(_keyless, type);
    }

    /// <summary>Whether <paramref name="type"/> is a cache entry or lock that takes a key, its first type argument.</summary>
    public bool IsKeyed(INamedTypeSymbol type)
    {
        return TypeLookup.Contains(_keyed, type);
    }

    /// <summary>Whether a key of <paramref name="type"/> can be formed without a function. An unknown type passes.</summary>
    public bool HasTextForm(ITypeSymbol type)
    {
        if (type.SpecialType == SpecialType.System_String || type.TypeKind is TypeKind.Enum or TypeKind.TypeParameter)
        {
            return true;
        }

        if (type.TypeKind == TypeKind.Error || _IsSpanFormattable(type))
        {
            return true;
        }

        foreach (var implemented in type.AllInterfaces)
        {
            if (implemented.TypeKind == TypeKind.Error || _IsSpanFormattable(implemented))
            {
                return true;
            }
        }

        return _WrapsString(type);
    }

    /// <summary>Whether <paramref name="type"/> is an ID over a string, directly or through other IDs.</summary>
    private bool _WrapsString(ITypeSymbol type)
    {
        // The bound only ends the walk over an ID that wraps itself, which the generator refuses.
        for (var depth = 0; depth < 16; depth++)
        {
            ITypeSymbol? wrapped = null;

            foreach (var implemented in type.AllInterfaces)
            {
                if (SymbolEqualityComparer.Default.Equals(implemented.OriginalDefinition, _generatedId))
                {
                    wrapped = implemented.TypeArguments[0];

                    break;
                }
            }

            if (wrapped is null || wrapped.SpecialType == SpecialType.System_String)
            {
                return wrapped is not null;
            }

            type = wrapped;
        }

        return false;
    }

    private bool _IsSpanFormattable(ITypeSymbol type)
    {
        return SymbolEqualityComparer.Default.Equals(type, _spanFormattable);
    }
}
