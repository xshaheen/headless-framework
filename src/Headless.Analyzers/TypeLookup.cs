// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Headless.Analyzers;

/// <summary>Finds the types a rule knows by name in one compilation, and matches a symbol against them.</summary>
internal static class TypeLookup
{
    /// <summary>Returns the types that <paramref name="compilation"/> references, in the order of their names.</summary>
    public static ImmutableArray<INamedTypeSymbol> Resolve(Compilation compilation, string[] metadataNames)
    {
        var builder = ImmutableArray.CreateBuilder<INamedTypeSymbol>(metadataNames.Length);

        foreach (var metadataName in metadataNames)
        {
            if (compilation.GetTypeByMetadataName(metadataName) is { } type)
            {
                builder.Add(type);
            }
        }

        return builder.ToImmutable();
    }

    /// <summary>Whether <paramref name="type"/>, whatever its type arguments, is one of <paramref name="candidates"/>.</summary>
    public static bool Contains(ImmutableArray<INamedTypeSymbol> candidates, INamedTypeSymbol type)
    {
        foreach (var candidate in candidates)
        {
            if (SymbolEqualityComparer.Default.Equals(candidate, type.OriginalDefinition))
            {
                return true;
            }
        }

        return false;
    }
}
