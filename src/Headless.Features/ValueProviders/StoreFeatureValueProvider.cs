// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.UnitOfWork;

namespace Headless.Features;

/// <summary>
/// Base class for <see cref="IFeatureValueProvider"/> implementations that delegate persistence to an
/// <see cref="IFeatureValueStore"/>. Subclasses override <see cref="Name"/> and may override
/// <see cref="NormalizeProviderKey"/> (or <see cref="NormalizeProviderKeyAsync"/>, when it needs I/O) to adapt the
/// incoming key before storage lookups.
/// </summary>
public abstract class StoreFeatureValueProvider(IFeatureValueStore store) : IEnlistableFeatureValueProvider
{
    /// <summary>Gets the underlying feature value store used for persistence.</summary>
    protected internal IFeatureValueStore Store { get; } = store;

    /// <summary>
    /// Whether this provider requires a non-null resolved key. When <see langword="true"/>, reads with a null resolved
    /// key return empty results without calling the store, and writes, clears, or deletes throw.
    /// </summary>
    internal virtual bool RequiresProviderKey => false;

    /// <summary>Error message used when <see cref="RequiresProviderKey"/> is <see langword="true"/> and the resolved key is null.</summary>
    private protected virtual string MissingProviderKeyMessage =>
        $"No provider key is active for provider '{Name}'. Pass an explicit provider key.";

    /// <summary>Creates the exception thrown when <see cref="RequiresProviderKey"/> is <see langword="true"/> and the resolved key is null.</summary>
    private protected virtual Exception CreateMissingProviderKeyException() =>
        new InvalidOperationException(MissingProviderKeyMessage);

    /// <inheritdoc/>
    public abstract string Name { get; }

    /// <inheritdoc/>
    public virtual async Task<string?> GetOrDefaultAsync(
        FeatureDefinition feature,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var pk = await NormalizeProviderKeyAsync(providerKey, cancellationToken).ConfigureAwait(false);

        if (pk is null && RequiresProviderKey)
        {
            return null;
        }

        return await Store.GetOrDefaultAsync(feature.Name, Name, pk, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public virtual async Task<List<FeatureValue>> GetAllAsync(
        FeatureDefinition[] features,
        string? providerKey = null,
        CancellationToken cancellationToken = default
    )
    {
        var names = features.Select(static x => x.Name).ToHashSet(StringComparer.Ordinal);
        var pk = await NormalizeProviderKeyAsync(providerKey, cancellationToken).ConfigureAwait(false);

        if (pk is null && RequiresProviderKey)
        {
            return _EmptyValues(names);
        }

        return await Store.GetAllAsync(names, Name, pk, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public virtual async Task SetAsync(
        FeatureDefinition feature,
        string value,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var pk = await _RequireProviderKeyAsync(providerKey, cancellationToken).ConfigureAwait(false);

        await Store.SetAsync(feature.Name, value, Name, pk, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public virtual async Task ClearAsync(
        FeatureDefinition feature,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var pk = await _RequireProviderKeyAsync(providerKey, cancellationToken).ConfigureAwait(false);

        await Store.DeleteAsync(feature.Name, Name, pk, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<string>> DeleteAllAsync(
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var pk = await _RequireProviderKeyAsync(providerKey, cancellationToken).ConfigureAwait(false);

        return await Store.DeleteAsync(Name, pk, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteAllAsync(
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(providerKeys);

        if (providerKeys.Count == 0)
        {
            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        }

        var (nonNullKeys, firstNullCallerKey) = await _NormalizeProviderKeysAsync(providerKeys, cancellationToken)
            .ConfigureAwait(false);
        var removedByKey = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        if (firstNullCallerKey is not null)
        {
            var committedNullNames = new HashSet<string>(StringComparer.Ordinal);

            try
            {
                using var committed = CommittedFeatureDeletes.CollectInto(committedNullNames);
                var nullRemoved = await Store
                    .DeleteAsync(Name, providerKey: null, cancellationToken)
                    .ConfigureAwait(false);

                if (nullRemoved.Count > 0)
                {
                    _MergeNames(removedByKey, firstNullCallerKey, nullRemoved);
                }
            }
            catch
            {
                if (committedNullNames.Count > 0)
                {
                    _MergeNames(removedByKey, firstNullCallerKey, committedNullNames);
                    CommittedFeatureDeletes.Report(removedByKey);
                }

                throw;
            }
        }

        if (nonNullKeys.Count > 0)
        {
            try
            {
                var batchRemoved = await Store.DeleteAsync(Name, nonNullKeys, cancellationToken).ConfigureAwait(false);

                foreach (var (key, names) in batchRemoved)
                {
                    _MergeNames(removedByKey, key, names);
                }
            }
            catch
            {
                if (removedByKey.Count > 0)
                {
                    CommittedFeatureDeletes.Report(removedByKey);
                }

                throw;
            }
        }

        return removedByKey.ToDictionary(
            static x => x.Key,
            static x => (IReadOnlyList<string>)x.Value,
            StringComparer.Ordinal
        );
    }

    /// <inheritdoc/>
    public virtual Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixAsync(
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(providerKeyPrefix);
        Argument.IsPortableKey(providerKeyPrefix);
        FeatureValueScopeValidation.EnsurePrefixDeleteAllowed(Name);
        ValidateDeletePrefix(providerKeyPrefix);

        return Store.DeleteByProviderKeyPrefixAsync(Name, providerKeyPrefix, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Writes straight to <see cref="IFeatureValueStore.SetAllAsync"/> without calling <see cref="SetAsync"/> or
    /// <see cref="ClearAsync"/>, so a subclass that overrides either of those must override this member as well.
    /// </remarks>
    public virtual async Task SetAllAsync(
        IReadOnlyList<KeyValuePair<FeatureDefinition, string?>> values,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var valuesByName = new Dictionary<string, string?>(values.Count, StringComparer.Ordinal);

        foreach (var (feature, value) in values)
        {
            valuesByName[feature.Name] = value;
        }

        var pk = await _RequireProviderKeyAsync(providerKey, cancellationToken).ConfigureAwait(false);

        await Store.SetAllAsync(valuesByName, Name, pk, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled.</exception>
    public virtual Task<IAsyncDisposable> HandleContextAsync(
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(DisposableFactory.EmptyAsync);
    }

    /// <inheritdoc/>
    public virtual async Task<string?> GetOrDefaultEnlistedAsync(
        IUnitOfWork unitOfWork,
        FeatureDefinition feature,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        var pk = await NormalizeProviderKeyAsync(providerKey, cancellationToken).ConfigureAwait(false);

        if (pk is null && RequiresProviderKey)
        {
            return null;
        }

        return await Store
            .GetOrDefaultEnlistedAsync(unitOfWork, feature.Name, Name, pk, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public virtual async Task<List<FeatureValue>> GetAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        FeatureDefinition[] features,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        var names = features.Select(static x => x.Name).ToHashSet(StringComparer.Ordinal);
        var pk = await NormalizeProviderKeyAsync(providerKey, cancellationToken).ConfigureAwait(false);

        if (pk is null && RequiresProviderKey)
        {
            return _EmptyValues(names);
        }

        return await Store.GetAllEnlistedAsync(unitOfWork, names, Name, pk, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public virtual async Task SetAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyList<KeyValuePair<FeatureDefinition, string?>> values,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        var valuesByName = new Dictionary<string, string?>(values.Count, StringComparer.Ordinal);

        foreach (var (feature, value) in values)
        {
            valuesByName[feature.Name] = value;
        }

        var pk = await _RequireProviderKeyAsync(providerKey, cancellationToken).ConfigureAwait(false);

        await Store.SetAllEnlistedAsync(unitOfWork, valuesByName, Name, pk, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<string>> DeleteAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        var pk = await _RequireProviderKeyAsync(providerKey, cancellationToken).ConfigureAwait(false);

        return await Store.DeleteEnlistedAsync(unitOfWork, Name, pk, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNull(providerKeys);

        if (providerKeys.Count == 0)
        {
            UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted feature delete");

            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        }

        var (nonNullKeys, firstNullCallerKey) = await _NormalizeProviderKeysAsync(providerKeys, cancellationToken)
            .ConfigureAwait(false);
        var removedByKey = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        if (firstNullCallerKey is not null)
        {
            var nullRemoved = await Store
                .DeleteEnlistedAsync(unitOfWork, Name, providerKey: null, cancellationToken)
                .ConfigureAwait(false);

            if (nullRemoved.Count > 0)
            {
                _MergeNames(removedByKey, firstNullCallerKey, nullRemoved);
            }
        }

        if (nonNullKeys.Count > 0)
        {
            var batchRemoved = await Store
                .DeleteEnlistedAsync(unitOfWork, Name, nonNullKeys, cancellationToken)
                .ConfigureAwait(false);

            foreach (var (key, names) in batchRemoved)
            {
                _MergeNames(removedByKey, key, names);
            }
        }

        return removedByKey.ToDictionary(
            static x => x.Key,
            static x => (IReadOnlyList<string>)x.Value,
            StringComparer.Ordinal
        );
    }

    /// <inheritdoc/>
    public virtual Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNullOrWhiteSpace(providerKeyPrefix);
        Argument.IsPortableKey(providerKeyPrefix);
        FeatureValueScopeValidation.EnsurePrefixDeleteAllowed(Name);
        ValidateDeletePrefix(providerKeyPrefix);

        return Store.DeleteByProviderKeyPrefixEnlistedAsync(unitOfWork, Name, providerKeyPrefix, cancellationToken);
    }

    /// <inheritdoc/>
    public virtual async Task<VersionedFeatureValues> GetAllVersionedAsync(
        IReadOnlyList<FeatureDefinition> features,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var names = features.Select(static x => x.Name).ToHashSet(StringComparer.Ordinal);
        var pk = await NormalizeProviderKeyAsync(providerKey, cancellationToken).ConfigureAwait(false);

        if (pk is null && RequiresProviderKey)
        {
            return new VersionedFeatureValues(
                _EmptyValues(names),
                FeatureValueVersion.Compute(Name, providerKey: null, names, [])
            );
        }

        return await Store.GetAllVersionedAsync(names, Name, pk, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public virtual async Task<string> SetAllVersionedAsync(
        IReadOnlyList<KeyValuePair<FeatureDefinition, string?>> values,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        var valuesByName = new Dictionary<string, string?>(values.Count, StringComparer.Ordinal);

        foreach (var (feature, value) in values)
        {
            valuesByName[feature.Name] = value;
        }

        var pk = await _RequireProviderKeyAsync(providerKey, cancellationToken).ConfigureAwait(false);

        return await Store
            .SetAllVersionedAsync(valuesByName, Name, pk, expectedVersion, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public virtual async Task<string> SetAllVersionedEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyList<KeyValuePair<FeatureDefinition, string?>> values,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken
    )
    {
        var valuesByName = new Dictionary<string, string?>(values.Count, StringComparer.Ordinal);

        foreach (var (feature, value) in values)
        {
            valuesByName[feature.Name] = value;
        }

        var pk = await _RequireProviderKeyAsync(providerKey, cancellationToken).ConfigureAwait(false);

        return await Store
            .SetAllVersionedEnlistedAsync(unitOfWork, valuesByName, Name, pk, expectedVersion, cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<string?> _RequireProviderKeyAsync(string? providerKey, CancellationToken cancellationToken)
    {
        var pk = await NormalizeProviderKeyAsync(providerKey, cancellationToken).ConfigureAwait(false);

        if (pk is null && RequiresProviderKey)
        {
            throw CreateMissingProviderKeyException();
        }

        return pk;
    }

    private static List<FeatureValue> _EmptyValues(HashSet<string> names)
    {
        return [.. names.Select(static name => new FeatureValue(name, Value: null))];
    }

    /// <summary>The key the default reads use for <paramref name="providerKey"/>.</summary>
    internal ValueTask<string?> ResolveProviderKeyAsync(string? providerKey, CancellationToken cancellationToken)
    {
        return NormalizeProviderKeyAsync(providerKey, cancellationToken);
    }

    private async ValueTask<(HashSet<string> NonNullKeys, string? FirstNullCallerKey)> _NormalizeProviderKeysAsync(
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        var nonNullKeys = new HashSet<string>(providerKeys.Count, StringComparer.Ordinal);
        string? firstNullCallerKey = null;

        foreach (var providerKey in providerKeys)
        {
            var normalized = await _RequireProviderKeyAsync(providerKey, cancellationToken).ConfigureAwait(false);

            if (normalized is null)
            {
                firstNullCallerKey ??= providerKey;
            }
            else
            {
                nonNullKeys.Add(normalized);
            }
        }

        return (nonNullKeys, firstNullCallerKey);
    }

    private static void _MergeNames(
        Dictionary<string, List<string>> target,
        string providerKey,
        IEnumerable<string> names
    )
    {
        if (!target.TryGetValue(providerKey, out var list))
        {
            list = [];
            target[providerKey] = list;
        }

        foreach (var name in names)
        {
            if (!list.Contains(name, StringComparer.Ordinal))
            {
                list.Add(name);
            }
        }
    }

    /// <summary>Transforms the caller-supplied <paramref name="providerKey"/> before passing it to the store. Returns <paramref name="providerKey"/> unchanged by default.</summary>
    /// <param name="providerKey">The raw provider key supplied by the caller.</param>
    /// <returns>The normalized key to use in store operations, or <see langword="null"/>.</returns>
    protected virtual string? NormalizeProviderKey(string? providerKey)
    {
        return providerKey;
    }

    /// <summary>
    /// Validates <paramref name="providerKeyPrefix"/> before a prefix delete reaches the store.
    /// Override in a custom composite-key provider (for example, to require the prefix to start with the active
    /// tenant scope delimiter) so unauthorized or cross-scope prefix deletes fail before any SQL runs.
    /// </summary>
    /// <param name="providerKeyPrefix">The non-empty, portable literal prefix supplied by the caller.</param>
    protected virtual void ValidateDeletePrefix(string providerKeyPrefix) { }

    /// <summary>
    /// Resolves the key every store operation uses. Calls <see cref="NormalizeProviderKey"/> by default; override it
    /// instead when resolving the key needs I/O.
    /// </summary>
    /// <param name="providerKey">The raw provider key supplied by the caller.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The normalized key to use in store operations, or <see langword="null"/>.</returns>
    protected virtual ValueTask<string?> NormalizeProviderKeyAsync(
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult(NormalizeProviderKey(providerKey));
    }
}
