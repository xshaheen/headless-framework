// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.UnitOfWork;

namespace Headless.Settings;

/// <summary>Base class for <see cref="ISettingValueProvider"/> implementations that delegate persistence to an <see cref="ISettingValueStore"/>.</summary>
public abstract class StoreSettingValueProvider(ISettingValueStore store) : IEnlistableSettingValueProvider
{
    /// <inheritdoc/>
    public abstract string Name { get; }

    /// <inheritdoc/>
    public abstract SettingScope Scope { get; }

    /// <inheritdoc/>
    public bool StoresEncryptedValues => true;

    internal ISettingValueStore Store { get; } = store;

    /// <summary>
    /// Whether this provider requires a non-null resolved key. When <see langword="true"/>, reads with a null resolved
    /// key return empty results without calling the store, and writes, clears, or deletes throw.
    /// </summary>
    internal virtual bool RequiresProviderKey => false;

    /// <inheritdoc/>
    public async Task<string?> GetOrDefaultAsync(
        SettingDefinition setting,
        string? providerKey = null,
        CancellationToken cancellationToken = default
    )
    {
        var pk = NormalizeProviderKey(providerKey);

        if (pk is null && RequiresProviderKey)
        {
            return null;
        }

        return await Store.GetOrDefaultAsync(setting.Name, Name, pk, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<List<SettingValue>> GetAllAsync(
        SettingDefinition[] settings,
        string? providerKey = null,
        CancellationToken cancellationToken = default
    )
    {
        var names = settings.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        var pk = NormalizeProviderKey(providerKey);

        if (pk is null && RequiresProviderKey)
        {
            return _EmptyValues(names);
        }

        return await Store.GetAllAsync(names, Name, pk, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task SetAsync(
        SettingDefinition setting,
        string value,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var pk = _RequireProviderKey(providerKey);

        await Store.SetAsync(setting.Name, value, Name, pk, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task ClearAsync(
        SettingDefinition setting,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var pk = _RequireProviderKey(providerKey);

        await Store.DeleteAsync(setting.Name, Name, pk, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> DeleteAllAsync(string? providerKey, CancellationToken cancellationToken)
    {
        var pk = _RequireProviderKey(providerKey);

        return Store.DeleteAsync(Name, pk, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteAllAsync(
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(providerKeys);

        if (providerKeys.Count == 0)
        {
            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        }

        var (nonNullKeys, firstNullCallerKey) = _NormalizeProviderKeys(providerKeys);
        var removedByKey = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        if (firstNullCallerKey is not null)
        {
            var committedNullNames = new HashSet<string>(StringComparer.Ordinal);

            try
            {
                using var committed = CommittedSettingDeletes.CollectInto(committedNullNames);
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
                    CommittedSettingDeletes.Report(removedByKey);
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
                    CommittedSettingDeletes.Report(removedByKey);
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
    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixAsync(
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(providerKeyPrefix);
        Argument.IsPortableKey(providerKeyPrefix);
        SettingValueScopeValidation.EnsurePrefixDeleteAllowed(Name);
        ValidateDeletePrefix(providerKeyPrefix);

        return Store.DeleteByProviderKeyPrefixAsync(Name, providerKeyPrefix, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task SetAllAsync(
        IReadOnlyList<KeyValuePair<SettingDefinition, string?>> values,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var pk = _RequireProviderKey(providerKey);
        var valuesByName = new Dictionary<string, string?>(values.Count, StringComparer.Ordinal);

        foreach (var (setting, value) in values)
        {
            valuesByName[setting.Name] = value;
        }

        await Store.SetAllAsync(valuesByName, Name, pk, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<string?> GetOrDefaultEnlistedAsync(
        IUnitOfWork unitOfWork,
        SettingDefinition setting,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        var pk = NormalizeProviderKey(providerKey);

        if (pk is null && RequiresProviderKey)
        {
            return Task.FromResult<string?>(null);
        }

        return Store.GetOrDefaultEnlistedAsync(unitOfWork, setting.Name, Name, pk, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<List<SettingValue>> GetAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        SettingDefinition[] settings,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        var names = settings.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        var pk = NormalizeProviderKey(providerKey);

        if (pk is null && RequiresProviderKey)
        {
            return Task.FromResult(_EmptyValues(names));
        }

        return Store.GetAllEnlistedAsync(unitOfWork, names, Name, pk, cancellationToken);
    }

    /// <inheritdoc/>
    public Task SetAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyList<KeyValuePair<SettingDefinition, string?>> values,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        var pk = _RequireProviderKey(providerKey);
        var valuesByName = new Dictionary<string, string?>(values.Count, StringComparer.Ordinal);

        foreach (var (setting, value) in values)
        {
            valuesByName[setting.Name] = value;
        }

        return Store.SetAllEnlistedAsync(unitOfWork, valuesByName, Name, pk, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> DeleteAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        var pk = _RequireProviderKey(providerKey);

        return Store.DeleteEnlistedAsync(unitOfWork, Name, pk, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNull(providerKeys);

        if (providerKeys.Count == 0)
        {
            UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted setting delete");

            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        }

        var (nonNullKeys, firstNullCallerKey) = _NormalizeProviderKeys(providerKeys);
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
    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNullOrWhiteSpace(providerKeyPrefix);
        Argument.IsPortableKey(providerKeyPrefix);
        SettingValueScopeValidation.EnsurePrefixDeleteAllowed(Name);
        ValidateDeletePrefix(providerKeyPrefix);

        return Store.DeleteByProviderKeyPrefixEnlistedAsync(unitOfWork, Name, providerKeyPrefix, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<VersionedSettingValues> GetAllVersionedAsync(
        IReadOnlyList<SettingDefinition> settings,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var names = settings.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        var pk = NormalizeProviderKey(providerKey);

        if (pk is null && RequiresProviderKey)
        {
            return Task.FromResult(
                new VersionedSettingValues(
                    _EmptyValues(names),
                    SettingValueVersion.Compute(Name, providerKey: null, names, [])
                )
            );
        }

        return Store.GetAllVersionedAsync(names, Name, pk, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<string> SetAllVersionedAsync(
        IReadOnlyList<KeyValuePair<SettingDefinition, string?>> values,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        var pk = _RequireProviderKey(providerKey);
        var valuesByName = new Dictionary<string, string?>(values.Count, StringComparer.Ordinal);

        foreach (var (setting, value) in values)
        {
            valuesByName[setting.Name] = value;
        }

        return Store.SetAllVersionedAsync(valuesByName, Name, pk, expectedVersion, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<string> SetAllVersionedEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyList<KeyValuePair<SettingDefinition, string?>> values,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken
    )
    {
        var pk = _RequireProviderKey(providerKey);
        var valuesByName = new Dictionary<string, string?>(values.Count, StringComparer.Ordinal);

        foreach (var (setting, value) in values)
        {
            valuesByName[setting.Name] = value;
        }

        return Store.SetAllVersionedEnlistedAsync(
            unitOfWork,
            valuesByName,
            Name,
            pk,
            expectedVersion,
            cancellationToken
        );
    }

    /// <summary>Creates the exception thrown when <see cref="RequiresProviderKey"/> is <see langword="true"/> and no key resolves.</summary>
    private protected virtual Exception CreateMissingProviderKeyException() =>
        new InvalidOperationException(
            $"No provider key is active for provider '{Name}'. Pass an explicit provider key."
        );

    private string? _RequireProviderKey(string? providerKey)
    {
        var pk = NormalizeProviderKey(providerKey);

        if (pk is null && RequiresProviderKey)
        {
            throw CreateMissingProviderKeyException();
        }

        return pk;
    }

    private static List<SettingValue> _EmptyValues(HashSet<string> names)
    {
        return [.. names.Select(static name => new SettingValue(name, Value: null))];
    }

    /// <summary>The key <see cref="GetOrDefaultAsync"/> reads the store with for <paramref name="providerKey"/>.</summary>
    internal string? ResolveProviderKey(string? providerKey)
    {
        return NormalizeProviderKey(providerKey);
    }

    private (HashSet<string> NonNullKeys, string? FirstNullCallerKey) _NormalizeProviderKeys(
        IReadOnlyCollection<string> providerKeys
    )
    {
        var nonNullKeys = new HashSet<string>(providerKeys.Count, StringComparer.Ordinal);
        string? firstNullCallerKey = null;

        foreach (var providerKey in providerKeys)
        {
            var normalized = _RequireProviderKey(providerKey);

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

    /// <summary>Normalizes the provider key before it is forwarded to the store. Override to apply provider-specific scoping logic.</summary>
    /// <param name="providerKey">The raw provider key supplied by the caller.</param>
    /// <returns>The normalized key to use when accessing the store, or <see langword="null"/> if not scoped.</returns>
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
}
