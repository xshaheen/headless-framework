// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Headless.Analyzers;

/// <summary>The cache and lock types of one compilation that take a key.</summary>
internal sealed class KeyTypes
{
    /// <summary>The contracts, whose implementations count too, and the classes that extend them.</summary>
    private static readonly string[] _CacheNames =
    [
        "Headless.Caching.ICache",
        "Headless.Caching.ICache`1",
        "Headless.Caching.IBufferCache",
        "Headless.Caching.BufferCacheExtensions",
        "Headless.Caching.CacheDefaultEntryExtensions",
        "Headless.Caching.CacheSourceSyncExtensions",
    ];

    private static readonly string[] _LockNames =
    [
        "Headless.DistributedLocks.IDistributedLock",
        "Headless.DistributedLocks.IDistributedReadWriteLock",
        "Headless.DistributedLocks.IDistributedSemaphoreProvider",
        "Headless.DistributedLocks.UnitOfWorkTransactionLocks",
        "Headless.DistributedLocks.DistributedReadWriteLockRequest",
        "Headless.DistributedLocks.DistributedSemaphoreRequest",
        "Headless.DistributedLocks.DistributedLockExtensions",
        "Headless.DistributedLocks.DistributedReadWriteLockExtensions",
        "Headless.DistributedLocks.SqlServer.SqlServerDistributedLock",
    ];

    private readonly ImmutableArray<INamedTypeSymbol> _caches;
    private readonly ImmutableArray<INamedTypeSymbol> _locks;

    private KeyTypes(ImmutableArray<INamedTypeSymbol> caches, ImmutableArray<INamedTypeSymbol> locks)
    {
        _caches = caches;
        _locks = locks;
    }

    /// <summary>Resolves the types, or returns <see langword="null"/> when the compilation references none of them.</summary>
    public static KeyTypes? Find(Compilation compilation)
    {
        var caches = TypeLookup.Resolve(compilation, _CacheNames);
        var locks = TypeLookup.Resolve(compilation, _LockNames);

        return caches.IsEmpty && locks.IsEmpty ? null : new KeyTypes(caches, locks);
    }

    /// <summary>
    /// Returns what a parameter takes in the contracts, by its name, or <see langword="null"/> when it is not a key: a
    /// prefix, a tag, and the value a typed lock key is given are not.
    /// </summary>
    public static KeyFamily? GetFamily(IParameterSymbol parameter)
    {
        return parameter.Name switch
        {
            // The entries of a bulk write. Its declared type tells it from a cached value that is itself a dictionary.
            "value"
                when parameter.OriginalDefinition.Type
                    is INamedTypeSymbol { Name: "IDictionary", TypeArguments: { Length: 2 } arguments }
                    && arguments[0].SpecialType == SpecialType.System_String => KeyFamily.Cache,
            "key" or "cacheKey" or "keys" or "cacheKeys" => KeyFamily.Cache,
            "resource" or "Resource" or "resources" => KeyFamily.Lock,
            _ => null,
        };
    }

    /// <summary>Whether <paramref name="type"/> declares members that take the string keys of <paramref name="family"/>.</summary>
    public bool TakesKeys(INamedTypeSymbol? type, KeyFamily family)
    {
        if (type is null)
        {
            return false;
        }

        return _IsOrImplements(type, family == KeyFamily.Cache ? _caches : _locks)
            // A member declared in an extension block belongs to a type nested in the static class.
            || (type.ContainingType is { IsStatic: true } holder && TakesKeys(holder, family));
    }

    private static bool _IsOrImplements(INamedTypeSymbol type, ImmutableArray<INamedTypeSymbol> candidates)
    {
        if (TypeLookup.Contains(candidates, type))
        {
            return true;
        }

        foreach (var implemented in type.AllInterfaces)
        {
            if (TypeLookup.Contains(candidates, implemented))
            {
                return true;
            }
        }

        return false;
    }
}
