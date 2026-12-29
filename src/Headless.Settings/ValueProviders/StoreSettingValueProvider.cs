// Copyright (c) Mahmoud Shaheen. All rights reserved.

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

    /// <summary>Normalizes the provider key before it is forwarded to the store. Override to apply provider-specific scoping logic.</summary>
    /// <param name="providerKey">The raw provider key supplied by the caller.</param>
    /// <returns>The normalized key to use when accessing the store, or <see langword="null"/> if not scoped.</returns>
    protected virtual string? NormalizeProviderKey(string? providerKey)
    {
        return providerKey;
    }
}
